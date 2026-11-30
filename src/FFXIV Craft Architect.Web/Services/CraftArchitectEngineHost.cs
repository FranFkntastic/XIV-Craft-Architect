using System.Text.Json;
using FFXIV_Craft_Architect.Core.Engine;
using FFXIV_Craft_Architect.Core.Models;
using Microsoft.JSInterop;

namespace FFXIV_Craft_Architect.Web.Services;

public sealed record CraftArchitectEngineCapability(bool IsExecutionEnabled);

public enum EngineCommandPriority
{
    Interactive = 0,
    UserRequestedDerivation = 1,
    Persistence = 2,
    Maintenance = 3
}

/// <summary>
/// Application-scoped owner of the managed browser Worker.
///
/// The host owns one replaceable Worker/client generation and serial command queue.
/// Constructing it does not start the second .NET runtime.
/// </summary>
public sealed class CraftArchitectEngineHost : IAsyncDisposable
{
    private static readonly TimeSpan BrowserComputationTimeout = TimeSpan.FromMinutes(5);
    private readonly CraftArchitectEngineCapability _capability;
    private readonly BrowserEngineWorkerTransport _workerTransport;
    private readonly EngineWorkerClient _client;
    private readonly object _queueSync = new();
    private readonly object _sessionSync = new();
    private readonly Dictionary<Guid, TaskCompletionSource<WorkerSessionResultEnvelope>>
        _pendingSessionCommands = [];
    private readonly Queue<QueuedCommand>[] _queues =
        Enum.GetValues<EngineCommandPriority>()
            .Select(_ => new Queue<QueuedCommand>())
            .ToArray();
    // Operations begun before an engine restart lose their Worker-side lease; this
    // maps each live operation to the restart epoch it began under.
    private readonly Dictionary<Guid, long> _operationEngineEpochs = [];
    private readonly ILogger<CraftArchitectEngineHost> _logger;
    private bool _queuePumpActive;
    private bool _disposed;
    private long _engineEpoch;

    public CraftArchitectEngineHost(
        CraftArchitectEngineCapability capability,
        IJSRuntime jsRuntime,
        ILogger<CraftArchitectEngineHost> logger)
    {
        _capability = capability ?? throw new ArgumentNullException(nameof(capability));
        ArgumentNullException.ThrowIfNull(jsRuntime);
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _workerTransport = new BrowserEngineWorkerTransport(jsRuntime);
        _workerTransport.MessageReceived += OnWorkerMessageReceived;
        _workerTransport.EngineEventReceived += OnEngineEventReceived;
        _client = new EngineWorkerClient(
            _workerTransport,
            cancellationTimeout: TimeSpan.FromSeconds(2),
            responseTimeout: BrowserComputationTimeout + TimeSpan.FromSeconds(10),
            transportTimeout: TimeSpan.FromSeconds(10),
            // Covers the leader's whole startup recovery budget in engine-worker-bootstrap.js
            // (3 attempts x 45 s startup timeout + 1 s and 4 s backoffs = 140 s), so a slow
            // retry or the exhaustion handoff finishes before this tab gives up on its own.
            startupTimeout: TimeSpan.FromSeconds(150));
    }

    internal EngineWorkerResultTiming? WorkerResultTiming => _client.LastResultTiming;

    public event EventHandler<WorkerSessionShellProjection>? CrossTabSessionProjectionReceived;

    /// <summary>Raised whenever <see cref="Health"/> or <see cref="LastEngineFailure"/> changes.</summary>
    public event Action? EngineHealthChanged;

    public EngineWorkerHealthStatus Health { get; private set; } = EngineWorkerHealthStatus.Unknown;

    /// <summary>The most recent physical Worker failure seen by this tab, kept for diagnostics.</summary>
    public EngineWorkerFailure? LastEngineFailure { get; private set; }

    /// <summary>
    /// Replaces the engine Worker immediately. This bypasses the command queue on
    /// purpose: it is the escape hatch for a queue stuck behind a wedged Worker.
    /// </summary>
    public async Task RestartEngineAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _logger.LogWarning(
            "Engine restart requested manually (client state {State}, health {Health}).",
            _client.State,
            Health);
        SetHealth(EngineWorkerHealthStatus.Restarting);
        try
        {
            var restartedInPlace = await _workerTransport.RequestEngineRestartAsync(
                "Restart engine was requested",
                cancellationToken);
            if (!restartedInPlace ||
                _client.State is EngineWorkerLifecycleState.Faulted or EngineWorkerLifecycleState.Stopped)
            {
                await _client.ForceTerminateAndRestartAsync(cancellationToken);
            }
        }
        catch
        {
            SetHealth(EngineWorkerHealthStatus.Unknown);
            throw;
        }
    }

    public Task<JsonElement?> GetEngineDiagnosticsAsync(
        CancellationToken cancellationToken = default) =>
        _workerTransport.GetEngineDiagnosticsAsync(cancellationToken);

    /// <summary>Developer Mode only: makes the next Workers fail startup, or stalls the live one.</summary>
    public Task InjectEngineFaultAsync(string mode, int count = 1, CancellationToken cancellationToken = default)
    {
        _logger.LogWarning("Developer fault injection requested: {Mode} x{Count}.", mode, count);
        return _workerTransport.InjectEngineFaultAsync(mode, count, cancellationToken);
    }

    private void OnEngineEventReceived(string kind, EngineWorkerFailure? failure)
    {
        if (failure is not null)
        {
            Interlocked.Increment(ref _engineEpoch);
            LastEngineFailure = failure;
            _logger.LogWarning(
                "Engine Worker {Kind}: {Code} (cause {Cause}): {Reason} Threshold: {Threshold}. " +
                "Attempt {Attempt}/{MaxAttempts}, outcome {Outcome}, {PendingCommands} pending command(s).",
                kind,
                failure.Code,
                failure.Cause,
                (failure.Reason ?? "no reason given").TrimEnd('.') + ".",
                failure.Threshold,
                failure.Attempt,
                failure.MaxAttempts,
                failure.Outcome,
                failure.PendingCommands);
            SetHealth(string.Equals(kind, "failed", StringComparison.Ordinal)
                ? EngineWorkerHealthStatus.Unavailable
                : EngineWorkerHealthStatus.Restarting);
            return;
        }

        if (string.Equals(kind, "ready", StringComparison.Ordinal))
        {
            if (Health is EngineWorkerHealthStatus.Restarting or EngineWorkerHealthStatus.Unavailable)
            {
                _logger.LogInformation(
                    "Engine Worker is ready again after {Code}.",
                    LastEngineFailure?.Code);
            }
            SetHealth(EngineWorkerHealthStatus.Ready);
        }
    }

    private void SetHealth(EngineWorkerHealthStatus health)
    {
        Health = health;
        EngineHealthChanged?.Invoke();
    }

    private Exception CreateEngineFailure(string code, string? message, string? threshold) =>
        new EngineWorkerUnavailableException(
            code,
            message ?? LastEngineFailure?.Message ?? "Calculation engine restarted before the command finished.",
            threshold ?? LastEngineFailure?.Threshold);

    public Task RestartAsync(CancellationToken cancellationToken = default) =>
        EnqueueAsync(
            EngineCommandPriority.Maintenance,
            async token =>
            {
                await _client.ForceTerminateAndRestartAsync(token);
                return true;
            },
            cancellationToken);

    public Task<WorkerSessionResultEnvelope> BootstrapSessionAsync(
        CancellationToken cancellationToken = default) =>
        EnqueueSessionCommandAsync(
            "bootstrap",
            expectedRevision: 0,
            new { },
            EngineCommandPriority.Interactive,
            cancellationToken);

    public Task<WorkerSessionResultEnvelope> GetShellProjectionAsync(
        long expectedRevision,
        CancellationToken cancellationToken = default) =>
        EnqueueSessionCommandAsync(
            "shell",
            expectedRevision,
            new { },
            EngineCommandPriority.Interactive,
            cancellationToken);

    public Task<WorkerSessionResultEnvelope> BeginOperationAsync(
        long expectedRevision,
        WorkerSessionOperationBeginRequest request,
        CancellationToken cancellationToken = default) =>
        EnqueueSessionCommandAsync(
            WorkerSessionCommandKinds.OperationBegin,
            expectedRevision,
            request,
            EngineCommandPriority.Interactive,
            cancellationToken,
            request.OperationId);

    public Task<WorkerSessionResultEnvelope> RenewOperationAsync(
        long expectedRevision,
        Guid operationId,
        CancellationToken cancellationToken = default) =>
        EnqueueSessionCommandAsync(
            WorkerSessionCommandKinds.OperationRenew,
            expectedRevision,
            new WorkerSessionOperationControlRequest(operationId),
            EngineCommandPriority.Interactive,
            cancellationToken,
            operationId);

    public Task<WorkerSessionResultEnvelope> CompleteOperationAsync(
        long expectedRevision,
        Guid operationId,
        CancellationToken cancellationToken = default) =>
        EnqueueSessionCommandAsync(
            WorkerSessionCommandKinds.OperationComplete,
            expectedRevision,
            new WorkerSessionOperationControlRequest(operationId),
            EngineCommandPriority.Interactive,
            cancellationToken,
            operationId);

    public Task<WorkerSessionResultEnvelope> AbortOperationAsync(
        long expectedRevision,
        Guid operationId,
        CancellationToken cancellationToken = default) =>
        EnqueueSessionCommandAsync(
            WorkerSessionCommandKinds.OperationAbort,
            expectedRevision,
            new WorkerSessionOperationControlRequest(operationId),
            EngineCommandPriority.Interactive,
            cancellationToken,
            operationId);

    public Task<WorkerSessionResultEnvelope> ReplaceSessionAsync(
        long expectedRevision,
        StoredPlan? storedPlan,
        bool trackStoredPlanIdentity,
        CancellationToken cancellationToken = default,
        Guid? operationId = null) =>
        EnqueueSessionCommandAsync(
            "replace",
            expectedRevision,
            new WorkerSessionReplacePayload(storedPlan, trackStoredPlanIdentity),
            EngineCommandPriority.Persistence,
            cancellationToken,
            operationId);

    public Task<WorkerSessionResultEnvelope> ExportSessionAsync(
        long expectedRevision,
        WorkerSessionExportRequest request,
        CancellationToken cancellationToken = default) =>
        EnqueueSessionCommandAsync(
            "export",
            expectedRevision,
            request,
            EngineCommandPriority.Interactive,
            cancellationToken);

    public Task<WorkerSessionResultEnvelope> GetRecipeProjectionAsync(
        long expectedRevision,
        CancellationToken cancellationToken = default) =>
        EnqueueSessionCommandAsync(
            WorkerSessionCommandKinds.RecipeProjection,
            expectedRevision,
            new { },
            EngineCommandPriority.Interactive,
            cancellationToken);

    public Task<WorkerSessionResultEnvelope> GetAcquisitionProjectionAsync(
        long expectedRevision,
        string filter,
        CancellationToken cancellationToken = default) =>
        EnqueueSessionCommandAsync(
            WorkerSessionCommandKinds.AcquisitionProjection,
            expectedRevision,
            new WorkerAcquisitionProjectionRequest(filter),
            EngineCommandPriority.Interactive,
            cancellationToken);

    public Task<WorkerSessionResultEnvelope> MutateProjectItemsAsync(
        long expectedRevision,
        WorkerProjectItemsMutation mutation,
        CancellationToken cancellationToken = default) =>
        EnqueueSessionCommandAsync(
            WorkerSessionCommandKinds.ProjectItemsMutation,
            expectedRevision,
            mutation,
            EngineCommandPriority.Interactive,
            cancellationToken);

    public Task<WorkerSessionResultEnvelope> MutatePlanIdentityAsync(
        long expectedRevision,
        WorkerPlanIdentityMutation mutation,
        CancellationToken cancellationToken = default,
        Guid? operationId = null) =>
        EnqueueSessionCommandAsync(
            WorkerSessionCommandKinds.PlanIdentityMutation,
            expectedRevision,
            mutation,
            EngineCommandPriority.Persistence,
            cancellationToken,
            operationId);

    public Task<WorkerSessionResultEnvelope> MutateStoredPlanRevisionAsync(
        long expectedRevision,
        WorkerStoredPlanRevisionMutation mutation,
        CancellationToken cancellationToken = default,
        Guid? operationId = null) =>
        EnqueueSessionCommandAsync(
            WorkerSessionCommandKinds.StoredPlanRevisionMutation,
            expectedRevision,
            mutation,
            EngineCommandPriority.Persistence,
            cancellationToken,
            operationId);

    public Task<WorkerSessionResultEnvelope> MutateActiveContextAsync(
        long expectedRevision,
        WorkerActiveContextMutation mutation,
        CancellationToken cancellationToken = default,
        Guid? operationId = null) =>
        EnqueueSessionCommandAsync(
            WorkerSessionCommandKinds.ActiveContextMutation,
            expectedRevision,
            mutation,
            EngineCommandPriority.UserRequestedDerivation,
            cancellationToken,
            operationId);

    public Task<WorkerSessionResultEnvelope> BuildRecipeAsync(
        long expectedRevision,
        WorkerRecipeBuildRequest request,
        CancellationToken cancellationToken = default,
        Guid? operationId = null) =>
        EnqueueSessionCommandAsync(
            WorkerSessionCommandKinds.RecipeBuild,
            expectedRevision,
            request,
            EngineCommandPriority.UserRequestedDerivation,
            cancellationToken,
            operationId);

    public Task<WorkerSessionResultEnvelope> MutateAcquisitionAsync(
        long expectedRevision,
        WorkerAcquisitionMutation mutation,
        CancellationToken cancellationToken = default,
        Guid? operationId = null) =>
        EnqueueSessionCommandAsync(
            WorkerSessionCommandKinds.AcquisitionMutation,
            expectedRevision,
            mutation,
            EngineCommandPriority.Interactive,
            cancellationToken,
            operationId);

    public Task<WorkerSessionResultEnvelope> GetMarketProjectionAsync(
        long expectedRevision,
        bool includeDetails = true,
        int? worldDetailItemId = null,
        CancellationToken cancellationToken = default) =>
        EnqueueSessionCommandAsync(
            WorkerSessionCommandKinds.MarketProjection,
            expectedRevision,
            new WorkerMarketProjectionRequest(includeDetails, worldDetailItemId),
            EngineCommandPriority.Interactive,
            cancellationToken);

    public Task<WorkerSessionResultEnvelope> RunMarketAnalysisAsync(
        long expectedRevision,
        WorkerMarketAnalysisRequest request,
        CancellationToken cancellationToken = default,
        Guid? operationId = null) =>
        EnqueueSessionCommandAsync(
            WorkerSessionCommandKinds.MarketAnalysisRun,
            expectedRevision,
            request,
            EngineCommandPriority.UserRequestedDerivation,
            cancellationToken,
            operationId);

    public Task<WorkerSessionResultEnvelope> PublishMarketEvidenceAsync(
        long expectedRevision,
        WorkerMarketEvidencePublicationRequest request,
        CancellationToken cancellationToken = default,
        Guid? operationId = null) =>
        EnqueueSessionCommandAsync(
            WorkerSessionCommandKinds.MarketEvidencePublication,
            expectedRevision,
            request,
            EngineCommandPriority.UserRequestedDerivation,
            cancellationToken,
            operationId);

    public Task<WorkerSessionResultEnvelope> StageMarketEvidenceAsync(
        long expectedRevision,
        WorkerMarketEvidencePublicationRequest request,
        CancellationToken cancellationToken = default,
        Guid? operationId = null) =>
        EnqueueSessionCommandAsync(
            WorkerSessionCommandKinds.MarketEvidencePublicationStage,
            expectedRevision,
            request,
            EngineCommandPriority.UserRequestedDerivation,
            cancellationToken,
            operationId);

    public Task<WorkerSessionResultEnvelope> ApplyMarketLensAsync(
        long expectedRevision,
        WorkerMarketLensMutation mutation,
        CancellationToken cancellationToken = default,
        Guid? operationId = null) =>
        EnqueueSessionCommandAsync(
            WorkerSessionCommandKinds.MarketLensMutation,
            expectedRevision,
            mutation,
            EngineCommandPriority.UserRequestedDerivation,
            cancellationToken,
            operationId);

    public Task<WorkerSessionResultEnvelope> RefreshMarketItemAsync(
        long expectedRevision,
        WorkerMarketItemRefreshRequest request,
        CancellationToken cancellationToken = default,
        Guid? operationId = null) =>
        EnqueueSessionCommandAsync(
            WorkerSessionCommandKinds.MarketItemRefresh,
            expectedRevision,
            request,
            EngineCommandPriority.UserRequestedDerivation,
            cancellationToken,
            operationId);

    public Task<WorkerSessionResultEnvelope> PublishMarketItemEvidenceAsync(
        long expectedRevision,
        WorkerMarketItemEvidencePublicationRequest request,
        CancellationToken cancellationToken = default,
        Guid? operationId = null) =>
        EnqueueSessionCommandAsync(
            WorkerSessionCommandKinds.MarketItemEvidencePublication,
            expectedRevision,
            request,
            EngineCommandPriority.UserRequestedDerivation,
            cancellationToken,
            operationId);

    public Task<WorkerSessionResultEnvelope> GetProcurementProjectionAsync(
        long expectedRevision,
        CancellationToken cancellationToken = default) =>
        EnqueueSessionCommandAsync(
            WorkerSessionCommandKinds.ProcurementProjection,
            expectedRevision,
            new { },
            EngineCommandPriority.Interactive,
            cancellationToken);

    public Task<WorkerSessionResultEnvelope> GetTradeProjectionAsync(
        long expectedRevision,
        bool includeCraftLabor,
        TradeMaterialPricingPolicy? materialPricingPolicy = null,
        CancellationToken cancellationToken = default,
        bool includeOutputPurchaseQuotes = false,
        WorkerRoutePaymentBasis? routePaymentBasis = null,
        IReadOnlyList<TradePayrollResponsibilityLine>? materialResponsibilities = null) =>
        EnqueueSessionCommandAsync(
            WorkerSessionCommandKinds.TradeProjection,
            expectedRevision,
            new WorkerTradeProjectionRequest(
                includeCraftLabor,
                materialPricingPolicy,
                includeOutputPurchaseQuotes,
                routePaymentBasis,
                materialResponsibilities),
            includeCraftLabor
                ? EngineCommandPriority.UserRequestedDerivation
                : EngineCommandPriority.Interactive,
            cancellationToken);

    public Task<WorkerSessionResultEnvelope> RunProcurementAsync(
        long expectedRevision,
        WorkerProcurementRequest request,
        CancellationToken cancellationToken = default,
        Guid? operationId = null) =>
        EnqueueSessionCommandAsync(
            WorkerSessionCommandKinds.ProcurementRun,
            expectedRevision,
            request,
            EngineCommandPriority.UserRequestedDerivation,
            cancellationToken,
            operationId);

    public Task<WorkerSessionResultEnvelope> SelectProcurementToleranceAsync(
        long expectedRevision,
        int travelTolerance,
        CancellationToken cancellationToken = default,
        Guid? operationId = null) =>
        EnqueueSessionCommandAsync(
            WorkerSessionCommandKinds.ProcurementToleranceMutation,
            expectedRevision,
            new WorkerProcurementToleranceMutation(travelTolerance),
            EngineCommandPriority.Interactive,
            cancellationToken,
            operationId);

    private Task<WorkerSessionResultEnvelope> EnqueueSessionCommandAsync<TPayload>(
        string commandKind,
        long expectedRevision,
        TPayload payload,
        EngineCommandPriority priority,
        CancellationToken cancellationToken,
        Guid? operationId = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_capability.IsExecutionEnabled)
        {
            throw new NotSupportedException("Worker-owned session execution is disabled.");
        }
        return EnqueueAsync(
            priority,
            async token =>
            {
                try
                {
                    return await SendSessionCommandCoreAsync(
                        commandKind,
                        expectedRevision,
                        payload,
                        token,
                        operationId);
                }
                catch (EngineWorkerUnavailableException ex) when (
                    ex.Code == EngineWorkerFailureCodes.Restarted &&
                    IsReadOnlySessionCommand(commandKind))
                {
                    // Reads change nothing, so the respawned Worker (which restores the
                    // committed session) can answer them. Mutations are never replayed.
                    _logger.LogWarning(
                        "Retrying read-only '{CommandKind}' once after engine restart: {Message}",
                        commandKind,
                        ex.Message);
                    return await SendSessionCommandCoreAsync(
                        commandKind,
                        expectedRevision,
                        payload,
                        token,
                        operationId);
                }
            },
            cancellationToken);
    }

    private static bool IsReadOnlySessionCommand(string commandKind) =>
        commandKind is "bootstrap" or "shell" or "export" or
            WorkerSessionCommandKinds.RecipeProjection or
            WorkerSessionCommandKinds.AcquisitionProjection or
            WorkerSessionCommandKinds.MarketProjection or
            WorkerSessionCommandKinds.ProcurementProjection or
            WorkerSessionCommandKinds.TradeProjection;

    private async Task<WorkerSessionResultEnvelope> SendSessionCommandCoreAsync<TPayload>(
        string commandKind,
        long expectedRevision,
        TPayload payload,
        CancellationToken cancellationToken,
        Guid? operationId)
    {
        var capability = await _client.StartAsync(cancellationToken);
        if (!capability.ExecutionSupported)
        {
            throw new NotSupportedException("The managed browser Worker is not ready for session commands.");
        }

        var commandId = Guid.NewGuid();
        var completion = new TaskCompletionSource<WorkerSessionResultEnvelope>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_sessionSync)
        {
            _pendingSessionCommands.Add(commandId, completion);
        }

        var command = new WorkerSessionCommandEnvelope(
            WorkerSessionProtocol.ContractVersion,
            commandKind,
            expectedRevision,
            JsonSerializer.SerializeToElement(payload, EngineJsonSerializerOptions.CreateWire()),
            operationId);
        var message = new EngineWorkerMessage(
            EngineWorkerClient.ProtocolVersion,
            WorkerSessionProtocol.CommandMessageKind,
            capability.Generation,
            commandId,
            commandId,
            JsonSerializer.SerializeToElement(command, EngineJsonSerializerOptions.CreateWire()));
        using var timeout = new CancellationTokenSource(BrowserComputationTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            timeout.Token);
        var engineEpoch = Interlocked.Read(ref _engineEpoch);
        try
        {
            await _workerTransport.SendAsync(message, linked.Token);
            var result = await completion.Task.WaitAsync(linked.Token);
            TrackOperationEngineEpoch(commandKind, operationId, result, engineEpoch);
            return result;
        }
        catch (OperationCanceledException) when (
            timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(
                "Worker session command {CommandKind} exceeded its {Timeout} deadline; replacing the engine Worker.",
                commandKind,
                BrowserComputationTimeout);
            await _client.ForceTerminateAndRestartAsync(CancellationToken.None);
            throw new EngineWorkerUnavailableException(
                EngineWorkerFailureCodes.Restarted,
                $"Calculation engine restarted: '{commandKind}' did not finish within " +
                $"{BrowserComputationTimeout.TotalMinutes:N0} minutes [command deadline].",
                "command deadline");
        }
        catch (EngineWorkerUnavailableException)
        {
            // The supervising leader already replaced the Worker; replacing it
            // again here would only restart the recovered one.
            throw;
        }
        catch when (
            string.Equals(commandKind, "replace", StringComparison.Ordinal) ||
            WorkerSessionCommandKinds.IsMutation(commandKind))
        {
            // A replacement mutates managed Worker state before IndexedDB commits its
            // revision. If the protocol or durable write fails, replace the Worker so
            // the next command reloads the last committed revision instead of observing
            // an uncommitted in-memory candidate.
            await _client.ForceTerminateAndRestartAsync(CancellationToken.None);
            throw;
        }
        finally
        {
            lock (_sessionSync)
            {
                _pendingSessionCommands.Remove(commandId);
            }
        }
    }

    private void TrackOperationEngineEpoch(
        string commandKind,
        Guid? operationId,
        WorkerSessionResultEnvelope result,
        long epochAtSend)
    {
        if (operationId is not { } id)
        {
            return;
        }

        lock (_sessionSync)
        {
            if (string.Equals(commandKind, WorkerSessionCommandKinds.OperationBegin, StringComparison.Ordinal))
            {
                if (result.Accepted)
                {
                    _operationEngineEpochs[id] = epochAtSend;
                }
                return;
            }
            if (commandKind is WorkerSessionCommandKinds.OperationComplete or WorkerSessionCommandKinds.OperationAbort)
            {
                _operationEngineEpochs.Remove(id);
                return;
            }
            if (result.Accepted ||
                result.RejectionCode is not ("operation-required" or "operation-superseded") ||
                !_operationEngineEpochs.TryGetValue(id, out var beganUnder) ||
                beganUnder == Interlocked.Read(ref _engineEpoch))
            {
                return;
            }
            _operationEngineEpochs.Remove(id);
        }

        // The fresh Worker never saw this operation. Name the restart instead of
        // reporting that the work "no longer owns the plan".
        throw CreateEngineFailure(EngineWorkerFailureCodes.Restarted, null, null);
    }

    private void OnWorkerMessageReceived(object? sender, EngineWorkerMessage message)
    {
        if (string.Equals(
                message.Kind,
                "cross-tab-session-projection",
                StringComparison.Ordinal))
        {
            if (message.Payload is { ValueKind: JsonValueKind.Object } payload &&
                payload.TryGetProperty("shell", out var shellJson) &&
                shellJson.Deserialize<WorkerSessionShellProjection>(
                    EngineJsonSerializerOptions.CreateWire()) is { } shell)
            {
                CrossTabSessionProjectionReceived?.Invoke(this, shell);
            }
            return;
        }

        if (message.ExecutionId is not { } commandId ||
            message.TransactionId != commandId ||
            message.Kind is not (WorkerSessionProtocol.ResultMessageKind or "protocol-error"))
        {
            return;
        }

        TaskCompletionSource<WorkerSessionResultEnvelope>? completion;
        lock (_sessionSync)
        {
            _pendingSessionCommands.TryGetValue(commandId, out completion);
        }
        if (completion is null)
        {
            return;
        }

        try
        {
            if (message.Kind == "protocol-error")
            {
                var detail = message.Payload?.GetProperty("message").GetString()
                    ?? "The Worker rejected the session command.";
                var code = message.Payload is { } payload &&
                    payload.TryGetProperty("code", out var codeJson) &&
                    codeJson.ValueKind == JsonValueKind.String
                        ? codeJson.GetString()
                        : null;
                if (EngineWorkerFailureCodes.IsEngineFailure(code))
                {
                    var threshold = message.Payload is { } failurePayload &&
                        failurePayload.TryGetProperty("threshold", out var thresholdJson) &&
                        thresholdJson.ValueKind == JsonValueKind.String
                            ? thresholdJson.GetString()
                            : null;
                    completion.TrySetException(CreateEngineFailure(code!, detail, threshold));
                    return;
                }
                completion.TrySetException(new InvalidOperationException(detail));
                return;
            }
            var result = message.Payload?.Deserialize<WorkerSessionResultEnvelope>(
                    EngineJsonSerializerOptions.CreateWire())
                ?? throw new InvalidOperationException("The Worker session result is empty.");
            completion.TrySetResult(result);
        }
        catch (Exception ex)
        {
            completion.TrySetException(ex);
        }
    }

    private Task<T> EnqueueAsync<T>(
        EngineCommandPriority priority,
        Func<CancellationToken, Task<T>> action,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(action);
        cancellationToken.ThrowIfCancellationRequested();

        var completion = new TaskCompletionSource<object?>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var queued = new QueuedCommand(
            async token => await action(token),
            completion,
            cancellationToken);
        var startPump = false;
        lock (_queueSync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _queues[(int)priority].Enqueue(queued);
            if (!_queuePumpActive)
            {
                _queuePumpActive = true;
                startPump = true;
            }
        }
        queued.RegisterCancellation();
        if (startPump)
        {
            _ = ProcessQueueAsync();
        }
        return AwaitTypedAsync<T>(completion.Task);
    }

    private async Task ProcessQueueAsync()
    {
        while (true)
        {
            QueuedCommand? command;
            lock (_queueSync)
            {
                command = DequeueNextCommand();
                if (command is null)
                {
                    _queuePumpActive = false;
                    return;
                }
            }

            if (command.Completion.Task.IsCompleted)
            {
                command.Dispose();
                continue;
            }

            try
            {
                var result = await command.Action(command.CancellationToken);
                command.Completion.TrySetResult(result);
            }
            catch (OperationCanceledException) when (command.CancellationToken.IsCancellationRequested)
            {
                command.Completion.TrySetCanceled(command.CancellationToken);
            }
            catch (Exception ex)
            {
                command.Completion.TrySetException(ex);
            }
            finally
            {
                command.Dispose();
            }
        }
    }

    private QueuedCommand? DequeueNextCommand()
    {
        foreach (var queue in _queues)
        {
            if (queue.Count > 0)
            {
                return queue.Dequeue();
            }
        }
        return null;
    }

    private static async Task<T> AwaitTypedAsync<T>(Task<object?> task) =>
        (T)(await task ?? throw new InvalidOperationException("The engine command returned no result."));

    public async ValueTask DisposeAsync()
    {
        List<QueuedCommand> abandoned = [];
        lock (_queueSync)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            foreach (var queue in _queues)
            {
                while (queue.Count > 0)
                {
                    abandoned.Add(queue.Dequeue());
                }
            }
        }
        foreach (var command in abandoned)
        {
            command.Completion.TrySetException(
                new ObjectDisposedException(nameof(CraftArchitectEngineHost)));
            command.Dispose();
        }
        TaskCompletionSource<WorkerSessionResultEnvelope>[] pendingSessionCommands;
        lock (_sessionSync)
        {
            pendingSessionCommands = _pendingSessionCommands.Values.ToArray();
            _pendingSessionCommands.Clear();
        }
        foreach (var pending in pendingSessionCommands)
        {
            pending.TrySetException(new ObjectDisposedException(nameof(CraftArchitectEngineHost)));
        }

        _workerTransport.MessageReceived -= OnWorkerMessageReceived;
        _workerTransport.EngineEventReceived -= OnEngineEventReceived;
        await _client.DisposeAsync();
    }

    private sealed class QueuedCommand(
        Func<CancellationToken, Task<object?>> action,
        TaskCompletionSource<object?> completion,
        CancellationToken cancellationToken) : IDisposable
    {
        private CancellationTokenRegistration _registration;

        public Func<CancellationToken, Task<object?>> Action { get; } = action;
        public TaskCompletionSource<object?> Completion { get; } = completion;
        public CancellationToken CancellationToken { get; } = cancellationToken;

        public void RegisterCancellation()
        {
            if (CancellationToken.CanBeCanceled)
            {
                _registration = CancellationToken.Register(
                    static state =>
                    {
                        var command = (QueuedCommand)state!;
                        command.Completion.TrySetCanceled(command.CancellationToken);
                    },
                    this);
            }
        }

        public void Dispose() => _registration.Dispose();
    }
}
