using System.Text.Json;
using FFXIV_Craft_Architect.Core.Engine;
using Microsoft.JSInterop;

namespace FFXIV_Craft_Architect.Web.Services;

public sealed class BrowserEngineWorkerTransport : IEngineWorkerTransport
{
    private const string ModulePath = "./engine-worker-bootstrap.js?v=4";
    private const string DefaultWorkspaceId = "active";
    private const string DefaultWorkerUrl = "engine-worker.js?v=4";
    private const int MaximumWorkerMessageCharacters = 16 * 1024 * 1024;
    private readonly IJSRuntime _jsRuntime;
    private readonly string _workerUrl;
    private readonly string _workspaceId;
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private readonly object _sync = new();
    private IJSObjectReference? _module;
    private IJSObjectReference? _controller;
    private DotNetObjectReference<BrowserEngineWorkerTransport>? _callback;
    private TaskCompletionSource<EngineWorkerCapability>? _startup;
    private EngineWorkerMessage? _activeExecution;
    private bool _requestFreshAuthorityOnNextStart;
    private bool _disposed;

    public BrowserEngineWorkerTransport(
        IJSRuntime jsRuntime,
        string workerUrl = DefaultWorkerUrl,
        string workspaceId = DefaultWorkspaceId)
    {
        _jsRuntime = jsRuntime ?? throw new ArgumentNullException(nameof(jsRuntime));
        _workerUrl = string.IsNullOrWhiteSpace(workerUrl)
            ? throw new ArgumentException("A Worker URL is required.", nameof(workerUrl))
            : workerUrl;
        _workspaceId = NormalizeWorkspaceId(workspaceId);
    }

    public event EventHandler<EngineWorkerMessage>? MessageReceived;

    /// <summary>Raised when the supervising leader tab reports a Worker restart, failure, or readiness.</summary>
    public event Action<string, EngineWorkerFailure?>? EngineEventReceived;

    /// <summary>
    /// Asks the engine authority to replace its physical Worker. Works whether this
    /// tab leads (restart in place) or follows (take over the lease). Returns false
    /// when this tab has no live controller to ask.
    /// </summary>
    public async Task<bool> RequestEngineRestartAsync(string reason, CancellationToken cancellationToken)
    {
        var controller = _controller;
        if (controller is null)
        {
            if (_module is not null)
            {
                await _module.InvokeVoidAsync("resetEngineSupervisor", cancellationToken, _workspaceId);
            }
            return false;
        }
        await controller.InvokeVoidAsync("restartEngine", cancellationToken, reason);
        return true;
    }

    public async Task<JsonElement?> GetEngineDiagnosticsAsync(CancellationToken cancellationToken)
    {
        var controller = _controller;
        return controller is null
            ? null
            : await controller.InvokeAsync<JsonElement>("getDiagnostics", cancellationToken);
    }

    public async Task InjectEngineFaultAsync(string mode, int count, CancellationToken cancellationToken)
    {
        if (string.Equals(mode, "startup", StringComparison.Ordinal))
        {
            _module ??= await _jsRuntime.InvokeAsync<IJSObjectReference>("import", cancellationToken, ModulePath);
            await _module.InvokeVoidAsync("scheduleEngineFault", cancellationToken, mode, count, _workspaceId);
            return;
        }
        if (_controller is { } controller)
        {
            await controller.InvokeVoidAsync("injectFault", cancellationToken, mode);
        }
    }

    [JSInvokable]
    public Task ReceiveEngineEvent(JsonElement engineEvent)
    {
        var (kind, failure) = EngineWorkerEventParser.Parse(engineEvent);
        if (string.Equals(kind, "failed", StringComparison.Ordinal) &&
            failure is not null &&
            _startup is { Task.IsCompleted: false } startup)
        {
            // Startup is waiting on a capability no Worker in this tab can give:
            // fail it now with the named cause instead of a generic deadline.
            startup.TrySetException(new EngineWorkerUnavailableException(
                EngineWorkerFailureCodes.Unavailable,
                failure.Message,
                failure.Threshold));
        }
        EngineEventReceived?.Invoke(kind, failure);
        return Task.CompletedTask;
    }

    public async Task<EngineWorkerCapability> StartAsync(long generation, CancellationToken cancellationToken)
    {
        if (generation <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(generation));
        }

        Task<EngineWorkerCapability> startupTask;
        await _lifecycle.WaitAsync(cancellationToken);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_controller is not null)
            {
                throw new InvalidOperationException("The browser engine Worker is already started.");
            }

            _startup = new TaskCompletionSource<EngineWorkerCapability>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_sync)
            {
                _activeExecution = null;
            }
            _callback ??= DotNetObjectReference.Create(this);
            _module ??= await _jsRuntime.InvokeAsync<IJSObjectReference>("import", cancellationToken, ModulePath);
            _controller = await _module.InvokeAsync<IJSObjectReference>(
                "createEngineWorkerController",
                cancellationToken,
                _callback,
                _workerUrl,
                _workspaceId,
                _requestFreshAuthorityOnNextStart);
            _requestFreshAuthorityOnNextStart = false;
            startupTask = _startup.Task;
            await _controller.InvokeVoidAsync("ping", cancellationToken, generation);
        }
        catch
        {
            _startup = null;
            throw;
        }
        finally
        {
            _lifecycle.Release();
        }

        return await startupTask.WaitAsync(cancellationToken);
    }

    public async Task SendAsync(EngineWorkerMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        var controller = _controller
            ?? throw new InvalidOperationException("The browser engine Worker has not started.");
        if (string.Equals(message.Kind, "execute", StringComparison.Ordinal))
        {
            lock (_sync)
            {
                _activeExecution = message;
            }
        }
        try
        {
            var messageJson = JsonSerializer.Serialize(message, EngineJsonSerializerOptions.CreateWire());
            await controller.InvokeVoidAsync(
                "sendJson",
                cancellationToken,
                messageJson,
                message.Generation,
                message.Kind);
        }
        catch
        {
            lock (_sync)
            {
                if (ReferenceEquals(_activeExecution, message))
                {
                    _activeExecution = null;
                }
            }
            throw;
        }
    }

    public async Task TerminateAsync(CancellationToken cancellationToken)
    {
        await _lifecycle.WaitAsync(cancellationToken);
        try
        {
            var controller = _controller;
            _startup?.TrySetCanceled(cancellationToken);
            _startup = null;
            if (controller is null)
            {
                return;
            }
            await controller.InvokeVoidAsync("terminate", cancellationToken);
            await controller.DisposeAsync();
            _controller = null;
            _requestFreshAuthorityOnNextStart = true;
            lock (_sync)
            {
                _activeExecution = null;
            }
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    [JSInvokable]
    public Task ReceiveMessage(JsonElement messageJson)
    {
        try
        {
            var message = messageJson.Deserialize<EngineWorkerMessage>(EngineJsonSerializerOptions.CreateWire())
                ?? throw new InvalidOperationException("The browser Worker message is empty.");
            ReceiveMessage(message);
        }
        catch (Exception ex)
        {
            ReportProtocolFailure(ex);
        }
        return Task.CompletedTask;
    }

    [JSInvokable]
    public Task ReceiveMessageJson(string messageJson)
    {
        try
        {
            if (messageJson.Length > MaximumWorkerMessageCharacters)
            {
                throw new InvalidOperationException("The browser Worker message exceeds its transport limit.");
            }
            var message = JsonSerializer.Deserialize<EngineWorkerMessage>(messageJson, EngineJsonSerializerOptions.CreateWire())
                ?? throw new InvalidOperationException("The browser Worker message is empty.");
            ReceiveMessage(message);
        }
        catch (Exception ex)
        {
            ReportProtocolFailure(ex);
        }
        return Task.CompletedTask;
    }

    private void ReceiveMessage(EngineWorkerMessage message)
    {
        if (string.Equals(message.Kind, "capability", StringComparison.Ordinal))
        {
            var capability = message.Payload?.Deserialize<EngineWorkerCapability>(EngineJsonSerializerOptions.CreateWire())
                ?? throw new InvalidOperationException("The browser Worker capability is missing.");
            _startup?.TrySetResult(capability);
        }
        else
        {
            if (message.Kind is "computation-result" or "protocol-error")
            {
                lock (_sync)
                {
                    if (_activeExecution is { } active &&
                        active.Generation == message.Generation &&
                        active.ExecutionId == message.ExecutionId &&
                        active.TransactionId == message.TransactionId)
                    {
                        _activeExecution = null;
                    }
                }
            }
            MessageReceived?.Invoke(this, message);
        }
    }

    [JSInvokable]
    public Task ReceiveError(string kind, string message)
    {
        var failure = new InvalidOperationException($"Browser engine Worker {kind}: {message}");
        ReportProtocolFailure(failure, $"worker-{kind}");
        return Task.CompletedTask;
    }

    private void ReportProtocolFailure(Exception failure, string code = "worker-message-invalid")
    {
        if (_startup is { Task.IsCompleted: false } startup)
        {
            startup.TrySetException(failure);
            return;
        }

        EngineWorkerMessage? active;
        lock (_sync)
        {
            active = _activeExecution;
            _activeExecution = null;
        }
        if (active is not null)
        {
            MessageReceived?.Invoke(
                this,
                new EngineWorkerMessage(
                    EngineWorkerClient.ProtocolVersion,
                    "protocol-error",
                    active.Generation,
                    active.ExecutionId,
                    active.TransactionId,
                    JsonSerializer.SerializeToElement(
                        new { code, message = failure.Message },
                        EngineJsonSerializerOptions.CreateWire())));
        }
    }

    private static string NormalizeWorkspaceId(string workspaceId)
    {
        if (string.IsNullOrWhiteSpace(workspaceId))
        {
            throw new ArgumentException("A Worker workspace id is required.", nameof(workspaceId));
        }

        var normalized = workspaceId.Trim().ToLowerInvariant();
        if (normalized.Length > 64 ||
            !char.IsAsciiLetterOrDigit(normalized[0]) ||
            normalized.Any(character =>
                !char.IsAsciiLetterOrDigit(character) &&
                character is not ('.' or '_' or '-')))
        {
            throw new ArgumentException(
                "A Worker workspace id must contain 1-64 letters, numbers, dots, underscores, or hyphens.",
                nameof(workspaceId));
        }

        return normalized;
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }
        await TerminateAsync(CancellationToken.None);
        await _lifecycle.WaitAsync();
        try
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            if (_module is not null)
            {
                await _module.DisposeAsync();
                _module = null;
            }
            _callback?.Dispose();
            _callback = null;
        }
        finally
        {
            _lifecycle.Release();
        }
    }
}
