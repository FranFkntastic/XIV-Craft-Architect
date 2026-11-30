using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FFXIV_Craft_Architect.Core.Models;
using FFXIV_Craft_Architect.Core.Services;
using FFXIV_Craft_Architect.LodestoneLookup.Services.ProfileHosting;

namespace FFXIV_Craft_Architect.LodestoneLookup.Services.TradeCompanies;

public sealed record HostedCompanyCommissionSnapshot(
    TradeCompanyRecordEnvelope Envelope,
    TradeOrder Order,
    CompanyRecordRevision CompanyRevision,
    string CompanyDisplayName);

public sealed record CompanyCommissionRecoveryTarget(
    Guid ParticipantGrantId,
    long NextParticipantCapabilityRevision);

public interface ICompanyCommissionPostCommitSink
{
    Task OnCommittedAsync(
        TradeCompanyAccessContext access,
        HostedCompanyCommissionSnapshot committed,
        CompanyCommissionActivityEvent activity,
        CancellationToken cancellationToken);
}

public sealed record RecordedCompanyCommissionCommand(
    string Fingerprint,
    CompanyCommissionClaim? ActiveClaim);

public sealed partial class HostedCompanyCommissionService(
    ProfileHostedTradeCompanyService companies,
    SqliteProfileHostStore profileHost,
    TimeProvider timeProvider,
    IEnumerable<ICompanyCommissionPostCommitSink> postCommitSinks,
    ILogger<HostedCompanyCommissionService> logger,
    ClaimMaterialPricing? claimPricing = null)
{
    private const decimal ClaimPriceChangeThresholdPercent = 5m;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<HostedCompanyCommissionSnapshot?> LoadOwnerAsync(
        TradeCompanyAccessContext access,
        Guid commissionId,
        CancellationToken cancellationToken = default)
    {
        RequireCompanyOperator(access);
        return await LoadMemberAsync(access, commissionId, cancellationToken);
    }

    public async Task<HostedCompanyCommissionSnapshot?> LoadMemberAsync(
        TradeCompanyAccessContext access,
        Guid commissionId,
        CancellationToken cancellationToken = default)
    {
        if (commissionId == Guid.Empty)
        {
            return null;
        }

        var canonicalAccess = ToCanonicalAccess(access);
        var record = await companies.LoadRecordAsync(
            canonicalAccess,
            TradeCompanyRecordKinds.Order,
            commissionId.ToString("D"),
            cancellationToken);
        if (record == null)
        {
            return null;
        }

        var order = DeserializeCanonicalOrder(record, access.CompanyId, commissionId);
        var profile = await companies.LoadCompanyProfileAsync(canonicalAccess, cancellationToken)
            ?? throw new InvalidOperationException(
                "The canonical Trade company profile is unavailable.");
        var companyRevision = await companies.LoadCompanyRevisionAsync(
            canonicalAccess,
            cancellationToken);
        return new HostedCompanyCommissionSnapshot(
            record,
            order,
            companyRevision,
            profile.Name);
    }

    public async Task<CompanyCommissionPublicBrief?> LoadPublicAsync(
        string publicBriefId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(publicBriefId);
        var ownership = await companies.ResolvePublicationOwnershipAsync(
            publicBriefId,
            cancellationToken);
        if (ownership == null)
        {
            return null;
        }

        var canonical = await companies.LoadPublicOrderAsync(
            ownership,
            publicBriefId,
            cancellationToken);
        if (canonical == null)
        {
            return null;
        }

        var order = canonical.Value.Order;
        ValidateCanonicalOrder(order, ownership.CompanyId, ownership.OrderId);
        var commission = order.CompanyCommission!;
        if (!string.Equals(
                commission.PublicMetadata.PublicBriefId,
                publicBriefId,
                StringComparison.Ordinal) ||
            commission.PublicMetadata.ViewState != CompanyCommissionPublicViewState.Published)
        {
            return null;
        }

        var publicAccess = await companies.ResolvePublicAccessAsync(
            ownership,
            publicBriefId,
            cancellationToken);
        var profile = publicAccess == null
            ? null
            : await companies.LoadCompanyProfileAsync(publicAccess, cancellationToken);
        if (profile == null)
        {
            throw new InvalidOperationException(
                "The canonical commission company profile is unavailable.");
        }
        return CompanyCommissionProjectionService.CreatePublicBrief(order, profile.Name);
    }

    public async Task<CompanyCommissionParticipantBrief?> LoadParticipantAsync(
        CompanyCommissionCapabilityResolution capability,
        CancellationToken cancellationToken = default)
    {
        if (capability.Kind != CompanyCommissionCapabilityKind.Participant ||
            capability.GrantId == null)
        {
            throw new UnauthorizedAccessException(
                "A participant capability is required.");
        }

        var ownership = await companies.ResolvePublicationOwnershipAsync(
            capability.PublicBriefId,
            cancellationToken);
        if (ownership == null ||
            ownership.CompanyId != capability.CompanyId ||
            ownership.OrderId != capability.CommissionId)
        {
            return null;
        }

        var canonical = await companies.LoadPublicOrderAsync(
            ownership,
            capability.PublicBriefId,
            cancellationToken);
        if (canonical == null)
        {
            return null;
        }

        var order = canonical.Value.Order;
        ValidateCanonicalOrder(order, ownership.CompanyId, ownership.OrderId);
        var grant = order.CompanyCommission!.ParticipantGrant;
        if (grant == null ||
            grant.GrantId != capability.GrantId ||
            grant.CapabilityRevision != capability.CapabilityRevision ||
            grant.RevokedAtUtc != null)
        {
            return null;
        }

        var publicAccess = await companies.ResolvePublicAccessAsync(
            ownership,
            capability.PublicBriefId,
            cancellationToken);
        var profile = publicAccess == null
            ? null
            : await companies.LoadCompanyProfileAsync(publicAccess, cancellationToken);
        if (profile == null)
        {
            throw new InvalidOperationException(
                "The canonical commission company profile is unavailable.");
        }
        return CompanyCommissionProjectionService.CreateParticipantBrief(order, profile.Name);
    }

    public async Task<CompanyCommissionRecoveryTarget?> LoadRecoveryTargetAsync(
        CompanyCommissionCapabilityResolution capability,
        CancellationToken cancellationToken = default)
    {
        if (capability.Kind != CompanyCommissionCapabilityKind.Recovery ||
            capability.GrantId == null)
        {
            return null;
        }

        var ownership = await companies.ResolvePublicationOwnershipAsync(
            capability.PublicBriefId,
            cancellationToken);
        if (ownership == null ||
            ownership.CompanyId != capability.CompanyId ||
            ownership.OrderId != capability.CommissionId)
        {
            return null;
        }

        var canonical = await companies.LoadPublicOrderAsync(
            ownership,
            capability.PublicBriefId,
            cancellationToken);
        var commission = canonical?.Order.CompanyCommission;
        if (commission?.RecoveryGrant is not
            {
                RedeemedAtUtc: null,
                RevokedAtUtc: null
            } recovery ||
            recovery.RecoveryGrantId != capability.GrantId ||
            recovery.RecoveryRevision != capability.CapabilityRevision ||
            commission.ParticipantGrant is not { RevokedAtUtc: null } participant ||
            participant.GrantId != recovery.ParticipantGrantId)
        {
            return null;
        }

        return new CompanyCommissionRecoveryTarget(
            participant.GrantId,
            checked(participant.CapabilityRevision + 1));
    }

    public async Task<CompanyCommissionCommandContext?> CreateCapabilityCommandContextAsync(
        CompanyCommissionCapabilityResolution capability,
        long expectedProjectionRevision,
        Guid commandId,
        int protocolVersion,
        CancellationToken cancellationToken = default,
        Guid? claimAccountId = null,
        int? claimTermsVersion = null)
    {
        if (commandId == Guid.Empty ||
            expectedProjectionRevision < 0 ||
            protocolVersion != CompanyCommissionProtocol.Version1)
        {
            return null;
        }

        var ownership = await companies.ResolvePublicationOwnershipAsync(
            capability.PublicBriefId,
            cancellationToken);
        if (ownership == null ||
            ownership.CompanyId != capability.CompanyId ||
            ownership.OrderId != capability.CommissionId)
        {
            return null;
        }

        var access = await companies.ResolvePublicAccessAsync(
            ownership,
            capability.PublicBriefId,
            cancellationToken);
        if (access == null)
        {
            return null;
        }

        var snapshot = await LoadOwnerAsync(
            access,
            capability.CommissionId,
            cancellationToken);
        var commission = snapshot?.Order.CompanyCommission;
        if (snapshot == null || commission == null)
        {
            return null;
        }

        var recordedReplay = commission.ProcessedCommands.Any(
            item => item.CommandId == commandId);
        if (!IsCapabilityAuthorized(capability, commission, recordedReplay) ||
            !recordedReplay &&
            !(capability.Kind == CompanyCommissionCapabilityKind.Claim &&
              commission.ClaimPriceReview?.IsRetry(claimAccountId, commandId, claimTermsVersion) == true) &&
            (commission.Activity.LastOrDefault()?.CommissionRevision ?? 0) !=
            expectedProjectionRevision)
        {
            return null;
        }

        return new CompanyCommissionCommandContext(
            capability.CompanyId,
            capability.CommissionId,
            snapshot.Envelope.RecordRevision,
            snapshot.CompanyRevision,
            commandId,
            protocolVersion);
    }

    /// <summary>
    /// True when the canonical commission already recorded this command, so a retry
    /// replays the committed outcome instead of acting as a new command.
    /// </summary>
    public async Task<bool> IsRecordedCommandAsync(
        CompanyCommissionCapabilityResolution capability,
        Guid commandId,
        CancellationToken cancellationToken = default) =>
        await LoadRecordedCommandAsync(capability, commandId, cancellationToken) != null;

    /// <summary>
    /// The recorded fingerprint of this command, with the commission's current claim,
    /// so a retry can be rebuilt in exactly the form that committed.
    /// </summary>
    public async Task<RecordedCompanyCommissionCommand?> LoadRecordedCommandAsync(
        CompanyCommissionCapabilityResolution capability,
        Guid commandId,
        CancellationToken cancellationToken = default)
    {
        if (commandId == Guid.Empty)
        {
            return null;
        }

        var ownership = await companies.ResolvePublicationOwnershipAsync(
            capability.PublicBriefId,
            cancellationToken);
        if (ownership == null ||
            ownership.CompanyId != capability.CompanyId ||
            ownership.OrderId != capability.CommissionId)
        {
            return null;
        }

        var canonical = await companies.LoadPublicOrderAsync(
            ownership,
            capability.PublicBriefId,
            cancellationToken);
        var commission = canonical?.Order.CompanyCommission;
        return commission?.ProcessedCommands.FirstOrDefault(item => item.CommandId == commandId)
            is { } processed
            ? new RecordedCompanyCommissionCommand(processed.Fingerprint, commission.ActiveClaim)
            : null;
    }

    public static bool MatchesRecordedFingerprint(
        ICompanyCommissionCommand command,
        RecordedCompanyCommissionCommand recorded) =>
        string.Equals(CreateFingerprint(command), recorded.Fingerprint, StringComparison.Ordinal);

    public Task<CompanyCommissionMutationResult> ExecuteCompanyAsync(
        TradeCompanyAccessContext access,
        ICompanyCommissionCompanyCommand command,
        CancellationToken cancellationToken = default) =>
        ExecuteCompanyCoreAsync(access, command, cancellationToken);

    /// <summary>
    /// The actor id a commissioner command records for this company access.
    /// </summary>
    public static string CommissionerActorId(TradeCompanyAccessContext access) =>
        $"company-grant:{access.GrantId:D}";

    private Task<CompanyCommissionMutationResult> ExecuteCompanyCoreAsync(
        TradeCompanyAccessContext access,
        ICompanyCommissionCompanyCommand command,
        CancellationToken cancellationToken)
    {
        var actor = new CompanyCommissionActor(
                CommissionerActorId(access),
                CompanyCommissionActorKind.Commissioner);
        return ExecuteAuthenticatedAsync(
            access,
            command,
            actor,
            CompanyCommissionSourceSurface.TradeArchitect,
            order => CompanyCommissionCommandWorkflow.Apply(
                order,
                command,
                actor,
                timeProvider.GetUtcNow().UtcDateTime),
            cancellationToken);
    }

    public Task<CompanyCommissionMutationResult> ExecuteMemberAsync(
        TradeCompanyAccessContext access,
        Guid accountProfileId,
        ICompanyCommissionParticipantCommand command,
        CancellationToken cancellationToken = default)
    {
        if (accountProfileId == Guid.Empty || access.GrantId != accountProfileId)
        {
            return Task.FromResult(Unauthorized());
        }

        var actor = new CompanyCommissionActor(
            $"account-profile:{accountProfileId:D}",
            CompanyCommissionActorKind.Crafter);
        return ExecuteAuthenticatedAsync(
            access,
            command,
            actor,
            CompanyCommissionSourceSurface.TradeArchitect,
            order => CompanyCommissionCommandWorkflow.Apply(
                order,
                command,
                actor,
                timeProvider.GetUtcNow().UtcDateTime),
            cancellationToken,
            requireCompanyOperator: false);
    }

    public async Task<CompanyCommissionParticipantBrief?> LoadMemberParticipantAsync(
        TradeCompanyAccessContext access,
        Guid commissionId,
        CancellationToken cancellationToken = default)
    {
        var snapshot = await LoadMemberAsync(access, commissionId, cancellationToken);
        return snapshot == null
            ? null
            : CompanyCommissionProjectionService.CreateParticipantBrief(
                snapshot.Order,
                snapshot.CompanyDisplayName);
    }

    public async Task<CompanyCommissionMutationResult> ExecuteCapabilityAsync(
        CompanyCommissionCapabilityResolution capability,
        ICompanyCommissionParticipantCommand command,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        var ownership = await companies.ResolvePublicationOwnershipAsync(
            capability.PublicBriefId,
            cancellationToken);
        if (ownership == null ||
            ownership.CompanyId != capability.CompanyId ||
            ownership.OrderId != capability.CommissionId)
        {
            return Unauthorized();
        }

        var access = await companies.ResolvePublicAccessAsync(
            ownership,
            capability.PublicBriefId,
            cancellationToken);
        if (access == null)
        {
            return Unauthorized();
        }

        var snapshot = await LoadOwnerAsync(
            access,
            capability.CommissionId,
            cancellationToken);
        var commission = snapshot?.Order.CompanyCommission;
        var recordedReplay = commission?.ProcessedCommands.Any(
            item => item.CommandId == command.Context.CommandId) == true;
        var authorized =
            commission != null &&
            IsCapabilityAuthorized(capability, commission, recordedReplay) &&
            (capability.Kind != CompanyCommissionCapabilityKind.Claim ||
             command is ClaimCompanyCommissionCommand) &&
            (capability.Kind != CompanyCommissionCapabilityKind.Recovery ||
             command is RedeemCompanyCommissionParticipantRecoveryCommand);
        if (!authorized)
        {
            return Unauthorized();
        }

        var actor = new CompanyCommissionActor(
            capability.Kind switch
            {
                CompanyCommissionCapabilityKind.Claim =>
                    $"claim-capability:{capability.CapabilityId:D}:" +
                    capability.CapabilityRevision,
                CompanyCommissionCapabilityKind.Recovery =>
                    $"recovery-grant:{capability.GrantId:D}",
                _ => $"participant-grant:{capability.GrantId:D}"
            },
            CompanyCommissionActorKind.Crafter);
        return await ExecuteAuthenticatedAsync(
            access,
            command,
            actor,
            CompanyCommissionSourceSurface.PublicBrief,
            order => CompanyCommissionCommandWorkflow.Apply(
                order,
                command,
                actor,
                timeProvider.GetUtcNow().UtcDateTime),
            cancellationToken);
    }

    /// <summary>
    /// The canonical commission behind a published brief, loaded with the publication's
    /// own access rather than a caller's company role.
    /// </summary>
    public async Task<HostedCompanyCommissionSnapshot?> LoadPublishedAsync(
        TradeCompanyPublicationOwnership ownership,
        string publicBriefId,
        CancellationToken cancellationToken = default)
    {
        var access = await companies.ResolvePublicAccessAsync(
            ownership,
            publicBriefId,
            cancellationToken);
        return access == null
            ? null
            : await LoadOwnerAsync(access, ownership.OrderId, cancellationToken);
    }

    /// <summary>
    /// Commits a claim whose authority is the signed-in account instead of a claim link.
    /// The caller has already checked that the account may claim this company's open
    /// commissions; the command must carry that account's evidence.
    /// </summary>
    public async Task<CompanyCommissionMutationResult> ExecuteAccountClaimAsync(
        TradeCompanyPublicationOwnership ownership,
        string publicBriefId,
        Guid accountProfileId,
        ClaimCompanyCommissionCommand command,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (accountProfileId == Guid.Empty ||
            command.AccountEvidence?.ProfileId != accountProfileId ||
            command.Context.CompanyId != ownership.CompanyId ||
            command.Context.CommissionId != ownership.OrderId)
        {
            return Unauthorized();
        }

        var access = await companies.ResolvePublicAccessAsync(
            ownership,
            publicBriefId,
            cancellationToken);
        if (access == null)
        {
            return Unauthorized();
        }

        var actor = new CompanyCommissionActor(
            $"account-profile:{accountProfileId:D}",
            CompanyCommissionActorKind.Crafter);
        return await ExecuteAuthenticatedAsync(
            access,
            command,
            actor,
            CompanyCommissionSourceSurface.PublicBrief,
            order => CompanyCommissionCommandWorkflow.Apply(
                order,
                command,
                actor,
                timeProvider.GetUtcNow().UtcDateTime),
            cancellationToken);
    }

    private async Task<CompanyCommissionMutationResult> ExecuteAuthenticatedAsync(
        TradeCompanyAccessContext access,
        ICompanyCommissionCommand command,
        CompanyCommissionActor actor,
        CompanyCommissionSourceSurface sourceSurface,
        Func<TradeOrder, CompanyCommissionDomainTransition> transition,
        CancellationToken cancellationToken,
        bool requireCompanyOperator = true)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(transition);
        if (requireCompanyOperator)
        {
            RequireCompanyOperator(access);
        }
        var canonicalAccess = ToCanonicalAccess(access);
        var context = command.Context;
        var fingerprint = CreateFingerprint(command);
        var validationError = ValidateCommandContext(access, context);
        if (validationError != null)
        {
            return Rejected("invalid_command", validationError);
        }

        var snapshot = requireCompanyOperator
            ? await LoadOwnerAsync(
                access,
                context.CommissionId,
                cancellationToken)
            : await LoadMemberAsync(
            access,
            context.CommissionId,
            cancellationToken);
        if (snapshot == null)
        {
            return new CompanyCommissionMutationResult(
                CompanyCommissionMutationStatus.NotFound,
                ErrorCode: "commission_missing",
                ErrorMessage: "The canonical company commission was not found.");
        }

        var replay = ResolvePriceReview(snapshot, command) ?? ResolveReplay(snapshot, context, fingerprint);
        if (replay != null)
        {
            if (replay.Status == CompanyCommissionMutationStatus.Replayed &&
                replay.Activity != null)
            {
                await NotifyPostCommitAsync(
                    canonicalAccess,
                    snapshot,
                    replay.Activity,
                    cancellationToken);
            }
            return replay;
        }
        if (snapshot.Envelope.RecordRevision != context.ExpectedObjectRevision ||
            snapshot.CompanyRevision != context.ExpectedCompanyRevision)
        {
            return new CompanyCommissionMutationResult(
                CompanyCommissionMutationStatus.Conflict,
                snapshot.Order,
                ErrorCode: "revision_conflict",
                ErrorMessage: "The hosted commission or company changed before the command was applied.");
        }

        var linkedPlanPublication = new LinkedPlanCommandPublication();
        var linkedPlanValidation = await ValidateLinkedPlanCommandAsync(
            access,
            snapshot.Order,
            command,
            linkedPlanPublication,
            cancellationToken);
        if (linkedPlanValidation != null)
        {
            return Rejected("linked_plan_invalid", linkedPlanValidation, snapshot.Order);
        }

        CompanyCommissionDomainTransition application;
        try
        {
            application = transition(TradeOrderWorkflow.CopyOrder(snapshot.Order));
        }
        catch (InvalidOperationException exception)
        {
            logger.LogWarning(exception,
                "Commission command {CommandType} refused for company {CompanyId}, commission {CommissionId}.",
                command.GetType().Name, context.CompanyId, context.CommissionId);
            if (command is ClaimCompanyCommissionCommand { AccountEvidence: null })
            {
                return Rejected("claim_requires_verified_discord_account",
                    "A new claim requires verified Discord account evidence.", snapshot.Order);
            }
            return Rejected("command_rejected", exception.Message, snapshot.Order);
        }

        var now = timeProvider.GetUtcNow().UtcDateTime;
        CompanyCommissionActivityEvent? refreshActivity = null;
        var priceConflict = false;
        var activityCommandId = context.CommandId;
        var activityFingerprint = fingerprint;
        var published = snapshot.Order.CompanyCommission!;
        var currentTerms = published.CurrentTerms;
        if (command is ClaimCompanyCommissionCommand { AccountEvidence: { } account } claim &&
            currentTerms.PricingEvidence.MaterialQuote?.IsExpired(now) == true &&
            // Terms agreed with a retired bonus keep their stored payment; never re-price them.
            currentTerms.Payment.HistoricalAmount == 0 &&
            !(published.ClaimPriceReview is { } review &&
              review.ProfileId == account.ProfileId && review.TermsVersion == claim.TermsVersion))
        {
            // The original transition above validated authority, claimability and named terms.
            // Keep its result as the fallback; all speculative changes stay off the stored order.
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(12));
            try
            {
                var pricing = claimPricing ?? throw new InvalidOperationException("Claim pricing is unavailable.");
                var revision = await pricing.PriceAsync(access, snapshot.Order, context, timeout.Token).WaitAsync(timeout.Token);
                now = timeProvider.GetUtcNow().UtcDateTime;
                var system = new CompanyCommissionActor("claim-pricing", CompanyCommissionActorKind.System, "Automatic pricing");
                var amended = CompanyCommissionCommandWorkflow.Apply(snapshot.Order, revision, system, now);
                var amendedOrder = amended.UpdatedOrder;
                var amendedCommission = amendedOrder.CompanyCommission!;
                var difference = Math.Abs(revision.Terms.Payment.Total - currentTerms.Payment.Total);
                if (difference > currentTerms.Payment.Total * ClaimPriceChangeThresholdPercent / 100m)
                {
                    activityFingerprint = CreateFingerprint(revision);
                    amendedOrder.CompanyCommission = amendedCommission with
                    {
                        ClaimPriceReview = new(account.ProfileId, revision.Terms.Version, context.CommandId)
                    };
                    application = amended;
                    actor = system;
                    sourceSurface = CompanyCommissionSourceSurface.System;
                    activityCommandId = revision.Context.CommandId;
                    priceConflict = true;
                }
                else
                {
                    var eventEntry = new CompanyCommissionActivityEvent
                    {
                        EventId = Guid.NewGuid(),
                        CommandId = revision.Context.CommandId,
                        CommissionId = context.CommissionId,
                        CommissionRevision = checked((amendedCommission.Activity.LastOrDefault()?.CommissionRevision ?? 0) + 1),
                        Actor = system,
                        SourceSurface = CompanyCommissionSourceSurface.System,
                        CreatedAtUtc = now,
                        Kind = amended.ActivityKind,
                        Visibility = amended.Visibility,
                        TermsVersion = revision.Terms.Version,
                        Comment = amended.Comment
                    };
                    amendedOrder.CompanyCommission = amendedCommission with { Activity = amendedCommission.Activity.Append(eventEntry).ToArray() };
                    amendedOrder.History = amendedOrder.History.Append(ProjectCompatibilityHistory(amendedOrder, eventEntry)).ToArray();
                    application = CompanyCommissionCommandWorkflow.Apply(amendedOrder, claim with { TermsVersion = revision.Terms.Version }, actor, now);
                    refreshActivity = eventEntry;
                }
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Claim pricing unchanged for commission {PublicId}, company {CompanyId}: {Reason}",
                    published.PublicMetadata.PublicBriefId, context.CompanyId,
                    timeout.IsCancellationRequested ? "Refresh timed out" : ex.Message);
            }
        }
        var updated = application.UpdatedOrder;
        ValidateTransition(snapshot.Order, updated, access.CompanyId);
        var commission = updated.CompanyCommission!;
        var nextCommissionRevision =
            checked((commission.Activity.LastOrDefault()?.CommissionRevision ?? 0) + 1);
        var activity = new CompanyCommissionActivityEvent
        {
            EventId = Guid.NewGuid(),
            CommandId = activityCommandId,
            CommissionId = context.CommissionId,
            CommissionRevision = nextCommissionRevision,
            Actor = actor,
            SourceSurface = sourceSurface,
            CreatedAtUtc = now,
            Kind = application.ActivityKind,
            Visibility = application.Visibility,
            TermsVersion = commission.CurrentTermsVersion,
            Comment = application.Comment,
            PayloadJson = application.PayloadJson
        };
        updated.CompanyCommission = commission with
        {
            UpdatedAtUtc = now,
            Activity = commission.Activity.Append(activity).ToArray(),
            ProcessedCommands = commission.ProcessedCommands
                .Append(new CompanyCommissionProcessedCommand(
                    activityCommandId,
                    activityFingerprint,
                    activity.EventId,
                    now))
                .ToArray()
        };
        updated.UpdatedAtUtc = now;
        if (activity.Kind != CompanyCommissionActivityKind.DraftUpdated)
        {
            updated.History = updated.History
                .Append(ProjectCompatibilityHistory(updated, activity))
                .ToArray();
        }

        var mutation = await companies.PutRecordAsync(
            canonicalAccess,
            TradeCompanyRecordKinds.Order,
            updated.Id.ToString("D"),
            JsonSerializer.Serialize(updated, JsonOptions),
            context.ExpectedObjectRevision,
            $"commission-command:{activityCommandId:D}",
            cancellationToken,
            linkedPlanPublication.CompanyRevision ?? context.ExpectedCompanyRevision);
        if (mutation.Success)
        {
            var committedEnvelope = mutation.Record
                ?? throw new InvalidOperationException(
                    "The hosted commission mutation returned no committed record.");
            var committed = new HostedCompanyCommissionSnapshot(
                committedEnvelope,
                updated,
                mutation.CompanyRevision
                ?? throw new InvalidOperationException(
                    "The hosted commission mutation returned no committed company revision."),
                snapshot.CompanyDisplayName);
            var result = new CompanyCommissionMutationResult(
                CompanyCommissionMutationStatus.Applied,
                updated,
                activity,
                ObjectRevision: committed.Envelope.RecordRevision,
                CompanyRevision: committed.CompanyRevision);
            if (refreshActivity != null)
            {
                await NotifyPostCommitAsync(canonicalAccess, committed, refreshActivity, cancellationToken);
            }
            await NotifyPostCommitAsync(canonicalAccess, committed, activity, cancellationToken);
            return priceConflict ? PriceChanged(result) : result;
        }

        var current = requireCompanyOperator
            ? await LoadOwnerAsync(access, context.CommissionId, cancellationToken)
            : await LoadMemberAsync(access, context.CommissionId, cancellationToken);
        var replayAfterConflict = current == null
            ? null
            : ResolvePriceReview(current, command) ?? ResolveReplay(current, context, fingerprint);
        if (replayAfterConflict != null)
        {
            if (replayAfterConflict.Status == CompanyCommissionMutationStatus.Replayed &&
                replayAfterConflict.Activity is { } replayActivity)
            {
                await NotifyPostCommitAsync(canonicalAccess, current!, replayActivity, cancellationToken);
            }
            return replayAfterConflict;
        }

        return new CompanyCommissionMutationResult(
                CompanyCommissionMutationStatus.Conflict,
                current?.Order,
                ErrorCode: mutation.ErrorCode ?? "revision_conflict",
                ErrorMessage: mutation.ErrorMessage ??
                    "The hosted commission changed before the command completed.");
    }

    private async Task NotifyPostCommitAsync(
        TradeCompanyAccessContext access,
        HostedCompanyCommissionSnapshot committed,
        CompanyCommissionActivityEvent activity,
        CancellationToken requestCancellationToken)
    {
        using var committedWork = new CancellationTokenSource(
            TimeSpan.FromSeconds(15));
        foreach (var sink in postCommitSinks)
        {
            try
            {
                await sink.OnCommittedAsync(
                    access,
                    committed,
                    activity,
                    committedWork.Token);
            }
            catch (Exception exception)
            {
                logger.LogError(
                    exception,
                    "Commission post-commit projection failed for company {CompanyId}, " +
                    "commission {CommissionId}, event {EventId}. The canonical command remains committed.",
                    access.CompanyId,
                    activity.CommissionId,
                    activity.EventId);
            }
        }
    }

    private static bool IsCapabilityAuthorized(
        CompanyCommissionCapabilityResolution capability,
        TradeCompanyCommission commission,
        bool recordedReplay) =>
        capability.Kind switch
        {
            CompanyCommissionCapabilityKind.Claim =>
                recordedReplay ||
                commission.ActiveClaim == null &&
                commission.ActiveClaimCapabilityRevision == capability.CapabilityRevision,
            CompanyCommissionCapabilityKind.Participant =>
                commission.ParticipantGrant is { RevokedAtUtc: null } participant &&
                participant.GrantId == capability.GrantId &&
                participant.CapabilityRevision == capability.CapabilityRevision,
            CompanyCommissionCapabilityKind.Recovery =>
                recordedReplay ||
                commission.RecoveryGrant is
                { RedeemedAtUtc: null, RevokedAtUtc: null } recovery &&
                recovery.RecoveryGrantId == capability.GrantId &&
                recovery.RecoveryRevision == capability.CapabilityRevision,
            _ => false
        };

    private static TradeCompanyAccessContext ToCanonicalAccess(
        TradeCompanyAccessContext access)
    {
        if (access.HostProfileId is not { } hostProfileId || hostProfileId == Guid.Empty)
        {
            throw new UnauthorizedAccessException(
                "The hosted company profile is unavailable.");
        }

        return new TradeCompanyAccessContext(
            access.CompanyId,
            hostProfileId,
            TradeCompanyRole.Owner,
            hostProfileId);
    }

    private static TradeOrder DeserializeCanonicalOrder(
        TradeCompanyRecordEnvelope record,
        CompanyId companyId,
        Guid commissionId)
    {
        try
        {
            var order = JsonSerializer.Deserialize<TradeOrder>(
                    record.PayloadJson,
                    JsonOptions)
                ?? throw new JsonException("The hosted Trade order is empty.");
            ValidateCanonicalOrder(order, companyId, commissionId);
            return order;
        }
        catch (JsonException exception)
        {
            throw new InvalidOperationException(
                "The canonical hosted Trade order could not be read.",
                exception);
        }
    }

    private static void ValidateCanonicalOrder(
        TradeOrder order,
        CompanyId companyId,
        Guid commissionId)
    {
        var commission = order.CompanyCommission;
        if (order.Id != commissionId ||
            commission == null ||
            commission.SchemaVersion != TradeCompanyCommission.CurrentSchemaVersion ||
            commission.CommissionId != order.Id ||
            commission.CompanyId != companyId ||
            commission.TermsVersions.Count == 0 ||
            commission.TermsVersions.All(item =>
                item.Version != commission.CurrentTermsVersion))
        {
            throw new InvalidOperationException(
                "The hosted Trade order does not contain a compatible canonical company commission.");
        }

        var outputLineIds = commission.CurrentTerms.Outputs
            .Select(item => item.LineId)
            .ToHashSet();
        var materialLineIds = commission.CurrentTerms.Materials
            .Where(item =>
                item.Responsibility == CommissionMaterialResponsibility.Provided)
            .Select(item => item.LineId)
            .ToHashSet();
        if (outputLineIds.Contains(Guid.Empty) ||
            outputLineIds.Count != commission.CurrentTerms.Outputs.Count ||
            commission.OutputProgress.Any(item =>
                !outputLineIds.Contains(item.LineId)) ||
            materialLineIds.Contains(Guid.Empty) ||
            commission.Gates.CompanyMaterials.PromisedQuantities.Any(item =>
                !materialLineIds.Contains(item.LineId)))
        {
            throw new InvalidOperationException(
                "The canonical commission line identities are incomplete or inconsistent.");
        }
    }

    private static void ValidateTransition(
        TradeOrder current,
        TradeOrder updated,
        CompanyId companyId)
    {
        if (updated.Id != current.Id ||
            updated.CompanyProfileId != current.CompanyProfileId ||
            updated.CompanyCommission == null ||
            updated.CompanyCommission.CommissionId != current.Id ||
            updated.CompanyCommission.CompanyId != companyId)
        {
            throw new InvalidOperationException(
                "A commission transition cannot change canonical ownership or identity.");
        }

        ValidateCanonicalOrder(updated, companyId, current.Id);
    }

    private static string? ValidateCommandContext(
        TradeCompanyAccessContext access,
        CompanyCommissionCommandContext context)
    {
        if (context.CompanyId != access.CompanyId ||
            context.CommissionId == Guid.Empty ||
            context.CommandId == Guid.Empty ||
            context.ExpectedObjectRevision.Value <= 0 ||
            context.ExpectedCompanyRevision.Value <= 0 ||
            !CompanyCommissionProtocol.IsSupportedOwnerCommandVersion(context.ProtocolVersion))
        {
            return "The command identity, revisions, or protocol are invalid.";
        }

        return null;
    }

    private async Task<string?> ValidateLinkedPlanCommandAsync(
        TradeCompanyAccessContext access,
        TradeOrder current,
        ICompanyCommissionCommand command,
        LinkedPlanCommandPublication publication,
        CancellationToken cancellationToken)
    {
        CompanyCommissionDraftWorkPackage? workPackage = command switch
        {
            AmendCompanyCommissionTermsCommand amend => amend.WorkPackage,
            UpdateCompanyCommissionDraftCommand update => update.WorkPackage,
            _ => null
        };
        if (command is AmendCompanyCommissionTermsCommand &&
            command.Context.ProtocolVersion == CompanyCommissionProtocol.Version2 &&
            workPackage == null)
        {
            return "Protocol v2 terms revisions require the complete work package.";
        }
        if (workPackage == null)
        {
            return null;
        }

        var changesLinkedPlan =
            !string.Equals(current.CraftPlanId, workPackage.CraftPlanId, StringComparison.Ordinal) ||
            current.CraftPlanSavedAtUtc != workPackage.CraftPlanSavedAtUtc ||
            current.CraftPlanLinkKind != workPackage.CraftPlanLinkKind;
        if (!changesLinkedPlan)
        {
            return null;
        }
        if (command.Context.ProtocolVersion != CompanyCommissionProtocol.Version2)
        {
            return "Changing a commission's linked plan requires protocol v2.";
        }
        if (workPackage.CraftPlanLinkKind != TradeOrderCraftPlanLinkKind.OrderGenerated ||
            string.IsNullOrWhiteSpace(workPackage.CraftPlanId) ||
            !workPackage.CraftPlanSavedAtUtc.HasValue)
        {
            return "The revised commission must reference an exact generated plan snapshot.";
        }

        var profileId = access.HostProfileId?.ToString("D");
        if (string.IsNullOrWhiteSpace(profileId))
        {
            return "The commission is not bound to a hosted profile.";
        }
        var hostedPlan = await profileHost.LoadObjectAsync(
            profileId,
            ProfileSyncCollections.Plans,
            workPackage.CraftPlanId,
            cancellationToken);
        if (hostedPlan is not { Deleted: false })
        {
            var grantProfileId = access.GrantId.ToString("D");
            var sourcePlan = await profileHost.LoadObjectAsync(
                grantProfileId,
                ProfileSyncCollections.Plans,
                workPackage.CraftPlanId,
                cancellationToken);
            if (sourcePlan is not { Deleted: false })
            {
                return "The exact linked plan snapshot is not present in this hosted profile.";
            }

            var sourceSnapshot = ProfileSyncPlanPayloadCodec.Deserialize(
                sourcePlan.PayloadJson,
                workPackage.CraftPlanId);
            if (sourceSnapshot.LinkedOrderId != current.Id ||
                sourceSnapshot.SavedAt != workPackage.CraftPlanSavedAtUtc.Value)
            {
                return "The hosted plan snapshot does not match this order and saved revision.";
            }

            var adopted = await profileHost.PutObjectAsync(
                profileId,
                ProfileSyncCollections.Plans,
                workPackage.CraftPlanId,
                sourcePlan.PayloadJson,
                expectedRevision: 0,
                ct: cancellationToken);
            if (!adopted.Success || adopted.Object is not { Deleted: false })
            {
                return adopted.ErrorMessage ??
                       "The revised linked plan could not be adopted by the hosted company profile.";
            }
            hostedPlan = adopted.Object;
            publication.CompanyRevision = new CompanyRecordRevision(adopted.ServerRevision);
        }

        var snapshot = ProfileSyncPlanPayloadCodec.Deserialize(
            hostedPlan.PayloadJson,
            workPackage.CraftPlanId);
        return snapshot.LinkedOrderId == current.Id &&
               snapshot.SavedAt == workPackage.CraftPlanSavedAtUtc.Value
            ? null
            : "The hosted plan snapshot does not match this order and saved revision.";
    }

    private sealed class LinkedPlanCommandPublication
    {
        public CompanyRecordRevision? CompanyRevision { get; set; }
    }

    private static CompanyCommissionMutationResult PriceChanged(CompanyCommissionMutationResult result) => result with
    {
        Status = CompanyCommissionMutationStatus.Conflict,
        ErrorCode = "claim_price_changed",
        ErrorMessage = "Material prices changed. Review the refreshed payment before claiming."
    };

    private static CompanyCommissionMutationResult? ResolvePriceReview(
        HostedCompanyCommissionSnapshot snapshot, ICompanyCommissionCommand command)
    {
        var commission = snapshot.Order.CompanyCommission!;
        if (command is not ClaimCompanyCommissionCommand claim ||
            commission.ClaimPriceReview is not { } review || review.TermsVersion != commission.CurrentTermsVersion ||
            !review.IsRetry(claim.AccountEvidence?.ProfileId, claim.Context.CommandId, claim.TermsVersion))
        {
            return null;
        }
        var activity = commission.Activity.Single(e => e.TermsVersion == review.TermsVersion &&
            e.Kind == CompanyCommissionActivityKind.TermsAmended && e.Actor.Kind == CompanyCommissionActorKind.System);
        return PriceChanged(new(CompanyCommissionMutationStatus.Conflict, snapshot.Order, activity,
            ObjectRevision: snapshot.Envelope.RecordRevision, CompanyRevision: snapshot.CompanyRevision));
    }

    private static CompanyCommissionMutationResult? ResolveReplay(
        HostedCompanyCommissionSnapshot snapshot,
        CompanyCommissionCommandContext context,
        string fingerprint)
    {
        var order = snapshot.Order;
        var commission = order.CompanyCommission;
        var prior = commission?.ProcessedCommands
            .SingleOrDefault(item => item.CommandId == context.CommandId);
        if (prior == null)
        {
            return null;
        }
        if (!string.Equals(prior.Fingerprint, fingerprint, StringComparison.Ordinal))
        {
            return Rejected(
                "command_id_reused",
                "The command ID was already used for a different payload.",
                order);
        }

        var activity = commission!.Activity.SingleOrDefault(
            item => item.EventId == prior.ActivityEventId &&
                    item.CommandId == prior.CommandId);
        if (activity == null)
        {
            throw new InvalidOperationException(
                "A processed commission command has no matching activity event.");
        }

        return new CompanyCommissionMutationResult(
            CompanyCommissionMutationStatus.Replayed,
            order,
            activity,
            ObjectRevision: snapshot.Envelope.RecordRevision,
            CompanyRevision: snapshot.CompanyRevision);
    }

    private static TradeOrderHistoryEvent ProjectCompatibilityHistory(
        TradeOrder order,
        CompanyCommissionActivityEvent activity) =>
        new()
        {
            Id = activity.EventId,
            CompanyProfileId = order.CompanyProfileId,
            OrderId = order.Id,
            Kind = activity.Kind switch
            {
                CompanyCommissionActivityKind.ClaimAccepted =>
                    TradeOrderHistoryEventKind.Assigned,
                CompanyCommissionActivityKind.DeliveryAccepted =>
                    TradeOrderHistoryEventKind.Closed,
                CompanyCommissionActivityKind.CommissionCanceled =>
                    TradeOrderHistoryEventKind.Closed,
                _ => TradeOrderHistoryEventKind.ManualNote
            },
            Note = activity.Comment ?? activity.Kind.ToString(),
            ToStatus = order.Status,
            CrafterId = order.AssignedCrafterId,
            CreatedAtUtc = activity.CreatedAtUtc
        };

    private static void RequireCompanyOperator(TradeCompanyAccessContext access)
    {
        if (access.GrantId == Guid.Empty ||
            access.Role is not (TradeCompanyRole.Operator or TradeCompanyRole.Owner))
        {
            throw new UnauthorizedAccessException(
                "A hosted company operator capability is required.");
        }
    }

    private static CompanyCommissionMutationResult Rejected(
        string code,
        string message,
        TradeOrder? order = null) =>
        new(
            CompanyCommissionMutationStatus.Rejected,
            order,
            ErrorCode: code,
            ErrorMessage: message);

    private static CompanyCommissionMutationResult Unauthorized() =>
        new(
            CompanyCommissionMutationStatus.Unauthorized,
            ErrorCode: "participant_capability_invalid",
            ErrorMessage: "The participant capability is invalid or no longer active.");

    private static string CreateFingerprint(ICompanyCommissionCommand command)
    {
        var payload = JsonSerializer.SerializeToNode(
                command,
                command.GetType(),
                JsonOptions)?.AsObject()
            ?? throw new InvalidOperationException(
                "The commission command payload could not be canonicalized.");
        payload.Remove("context");
        var material =
            $"{command.GetType().FullName}:{payload.ToJsonString(JsonOptions)}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(material)));
    }

}
