using System.Text.Json;
using FFXIV_Craft_Architect.Core.Models;
using FFXIV_Craft_Architect.Core.Services;
using FFXIV_Craft_Architect.LodestoneLookup.Services.CommissionBriefs;
using FFXIV_Craft_Architect.LodestoneLookup.Services.TradeCompanies;

namespace FFXIV_Craft_Architect.LodestoneLookup.Services.Discord;

public sealed record DiscordDirectPublicationResult(
    DiscordPublicationCreateStatus Status,
    DiscordPublicationRecord? Publication,
    string? Error = null)
{
    public bool Success =>
        Status is DiscordPublicationCreateStatus.Created or DiscordPublicationCreateStatus.Replayed;
}

public sealed record DiscordNewPublicationResult(
    DiscordDirectPublicationResult Delivery,
    PublishedCommissionBrief? Brief,
    bool OrderCommitted = false)
{
    public bool Success => Delivery.Success && Brief != null;
}

public interface IDiscordPublicationRefresher
{
    Task RefreshOrderAsync(
        TradeCompanyAccessContext access,
        Guid orderId,
        CancellationToken cancellationToken = default);
}

internal sealed record DiscordInteractionClaimLink(
    Uri ClaimUrl,
    Guid CapabilityId,
    long CapabilityRevision);

internal interface IDiscordInteractionClaimLinkIssuer
{
    Task<DiscordInteractionClaimLink?> IssueInteractionClaimLinkAsync(
        DiscordPublicationRecord publication,
        CancellationToken cancellationToken = default);
}

public sealed class DiscordPublicationService(
    ProfileHostedTradeCompanyService companies,
    DiscordCompanyOrderAdapter orders,
    SqliteCommissionBriefStore briefs,
    SqliteCompanyCommissionCapabilityStore capabilities,
    SqliteDiscordCollaborationStore collaboration,
    DiscordCommissionOptions options,
    CommissionBriefOptions commissionBriefOptions,
    TimeProvider timeProvider,
    IDiscordApiClient discordApi,
    ILogger<DiscordPublicationService> logger) :
    IDiscordPublicationRefresher,
    IDiscordInteractionClaimLinkIssuer
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private async Task<DiscordDirectPublicationResult> PublishExistingBriefAsync(
        TradeCompanyAccessContext access,
        string publicId,
        string idempotencyKey,
        DiscordCompanyInstallationBinding installation,
        CancellationToken cancellationToken = default)
    {
        RequireOperator(access);
        ArgumentException.ThrowIfNullOrWhiteSpace(publicId);
        ArgumentException.ThrowIfNullOrWhiteSpace(idempotencyKey);

        var published = await briefs.LoadAsync(publicId, cancellationToken);
        if (published?.Ownership is not { } ownership ||
            ownership.CompanyId != access.CompanyId)
        {
            return Conflict("The commission brief is not bound to the authenticated company.");
        }

        var canonicalOwnership = await companies.ResolvePublicationOwnershipAsync(
            publicId,
            cancellationToken);
        if (canonicalOwnership != ownership)
        {
            return Conflict("The canonical publication ownership could not be verified.");
        }

        var order = await orders.LoadOrderAsync(access, ownership.OrderId, cancellationToken);
        if (order == null ||
            !string.Equals(
                order.Order.CommissionPublication?.PublicId,
                publicId,
                StringComparison.Ordinal) ||
            order.Order.CommissionPublication?.Ownership != ownership)
        {
            return Conflict("The commission brief is not bound to the current Trade order revision.");
        }

        if (!TryResolveCanonicalPublicUrl(publicId, out var publicUrl) ||
            !string.Equals(
                order.Order.CommissionPublication?.PublicUrl,
                publicUrl,
                StringComparison.Ordinal))
        {
            return Conflict(
                "The commission brief URL does not match the canonical public page.");
        }

        if (!options.CanPublishDirectly)
        {
            return Conflict("Discord direct publishing is not configured.");
        }

        var now = timeProvider.GetUtcNow();
        var state = ResolvePublicationState(order.Order);
        var claimUrl = await IssueClaimUrlAsync(
            order.Order,
            publicUrl,
            state,
            cancellationToken);
        var actionToken = SqliteDiscordCollaborationStore.CreateActionToken();
        var projection = await CreateCanonicalProjectionAsync(
            access,
            order.Order,
            order.Envelope.RecordRevision,
            publicUrl,
            claimUrl,
            cancellationToken);
        var initialPayload = CompanyCommissionDiscordMessage.CreatePublication(
            projection,
            actionToken,
            options.CrafterWorkspaceEnabled);
        var created = await collaboration.CreatePublicationAsync(
            ownership,
            publicId,
            published.Version,
            idempotencyKey,
            actionToken,
            installation.ResolveChannelId(state),
            state,
            JsonSerializer.Serialize(initialPayload, JsonOptions),
            now,
            cancellationToken);
        return new DiscordDirectPublicationResult(
            created.Status,
            created.Publication,
            created.Error);
    }

    public async Task<DiscordNewPublicationResult> PublishNewBriefAsync(
        TradeCompanyAccessContext access,
        Guid orderId,
        CompanyRecordRevision orderRevision,
        CommissionBriefDocument brief,
        string idempotencyKey,
        CancellationToken cancellationToken = default)
    {
        RequireOperator(access);
        if (orderId == Guid.Empty || orderRevision.Value <= 0)
        {
            return NewPublicationConflict(
                "Discord publication requires a revisioned canonical Trade order.");
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(idempotencyKey);
        if (idempotencyKey.Length > 120)
        {
            return NewPublicationConflict("The publication idempotency key is too long.");
        }

        var validationError = CommissionBriefValidator.Validate(brief);
        if (validationError != null)
        {
            return NewPublicationConflict(validationError);
        }

        var ownership = new TradeCompanyPublicationOwnership(
            access.CompanyId,
            orderId,
            orderRevision);
        var expectedPublicId = SqliteCommissionBriefStore.CreateCompanyPublicId(
            ownership,
            idempotencyKey);
        if (!TryResolveCanonicalPublicUrl(expectedPublicId, out var publicUrl))
        {
            return NewPublicationConflict(
                "Discord and commission-link canonical URLs are not configured consistently.");
        }
        var order = await orders.LoadOrderAsync(access, orderId, cancellationToken);
        if (order == null)
        {
            return NewPublicationConflict(
                "The canonical Trade order is unavailable.");
        }
        var attachedPublication = order.Order.CommissionPublication;
        var alreadyBound =
            attachedPublication != null &&
            string.Equals(
                attachedPublication.PublicId,
                expectedPublicId,
                StringComparison.Ordinal) &&
            attachedPublication.Ownership == ownership;
        if (alreadyBound && attachedPublication!.RevokedAtUtc != null)
        {
            return NewPublicationConflict(
                "The canonical Trade order publication was already revoked.");
        }
        if (order.Envelope.RecordRevision != orderRevision && !alreadyBound)
        {
            return NewPublicationConflict(
                "The Trade order changed before publication began.");
        }

        if (!alreadyBound)
        {
            try
            {
                TradeCompanyCommissionMigrationService
                    .RequireCanonicalBriefMatchesCurrentTerms(order.Order, brief);
            }
            catch (InvalidOperationException exception)
            {
                return NewPublicationConflict(exception.Message);
            }
        }

        if (!options.CanPublishDirectly)
        {
            return NewPublicationConflict(
                "Discord direct publishing is not configured.");
        }

        var installation = await collaboration.ResolveCompanyInstallationAsync(
            access.CompanyId,
            cancellationToken);
        if (installation == null)
        {
            return NewPublicationConflict(
                "The hosted Trade company does not have a ready Discord installation.");
        }

        PublishedCommissionBrief published;
        try
        {
            published = await briefs.CreateCompanyOwnedAsync(
                brief,
                ownership,
                idempotencyKey,
                cancellationToken);
        }
        catch (InvalidOperationException exception)
        {
            return NewPublicationConflict(exception.Message);
        }

        TradeCompanyMutationResult ownershipMutation;
        try
        {
            ownershipMutation = await companies.PutRecordAsync(
                access,
                TradeCompanyRecordKinds.Publication,
                published.PublicId,
                JsonSerializer.Serialize(ownership, JsonOptions),
                CompanyRecordRevision.None,
                $"publication:{idempotencyKey}",
                cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            await DiscardUncommittedBriefAsync(
                published,
                ownership,
                cancellationToken);
            return new DiscordNewPublicationResult(
                Conflict(
                    $"Canonical publication ownership could not be recorded: {exception.Message}"),
                published,
                OrderCommitted: false);
        }

        if (!ownershipMutation.Success &&
            await companies.ResolvePublicationOwnershipAsync(
                published.PublicId,
                cancellationToken) != ownership)
        {
            await DiscardUncommittedBriefAsync(
                published,
                ownership,
                cancellationToken);
            return new DiscordNewPublicationResult(
                Conflict(
                    ownershipMutation.ErrorMessage ??
                    "Canonical publication ownership could not be recorded."),
                published,
                OrderCommitted: false);
        }

        TradeCompanyMutationResult orderMutation;
        if (order.Envelope.RecordRevision == orderRevision)
        {
            var publishedOrder = TradeOrderWorkflow.CopyOrder(order.Order);
            publishedOrder.CommissionPublication = new TradeCommissionPublication
            {
                PublicId = published.PublicId,
                PublicUrl = publicUrl,
                Version = published.Version,
                PublishedAtUtc = published.PublishedAtUtc,
                IsTestFixture = published.Brief.IsTestFixture,
                Ownership = ownership
            };
            publishedOrder.UpdatedAtUtc = published.PublishedAtUtc;
            publishedOrder.History = publishedOrder.History
                .Append(new TradeOrderHistoryEvent
                {
                    Id = Guid.NewGuid(),
                    CompanyProfileId = publishedOrder.CompanyProfileId,
                    OrderId = publishedOrder.Id,
                    Kind = TradeOrderHistoryEventKind.CommissionPublished,
                    Note = $"Published Discord commission brief v{published.Version}.",
                    CreatedAtUtc = published.PublishedAtUtc
                })
                .ToArray();
            publishedOrder = TradeCompanyCommissionMigrationService.BindPublishedBrief(
                publishedOrder,
                published,
                published.PublishedAtUtc);
            var expectedCompanyRevision = await companies.LoadCompanyRevisionAsync(
                access,
                cancellationToken);
            orderMutation = await companies.PutRecordAsync(
                access,
                TradeCompanyRecordKinds.Order,
                orderId.ToString("D"),
                JsonSerializer.Serialize(publishedOrder, JsonOptions),
                orderRevision,
                $"publication-order:{idempotencyKey}",
                cancellationToken,
                expectedCompanyRevision);
            if (!orderMutation.Success)
            {
                var current = await orders.LoadOrderAsync(
                    access,
                    orderId,
                    cancellationToken);
                if (string.Equals(
                        current?.Order.CommissionPublication?.PublicId,
                        published.PublicId,
                        StringComparison.Ordinal))
                {
                    orderMutation = new TradeCompanyMutationResult(
                        TradeCompanyMutationStatus.Replayed,
                        current!.Envelope);
                }
                else
                {
                    await DiscardUncommittedBriefAsync(
                        published,
                        ownership,
                        cancellationToken);
                    return new DiscordNewPublicationResult(
                        Conflict(
                            orderMutation.ErrorMessage ??
                            "The Trade order changed before publication completed."),
                        published,
                        OrderCommitted: false);
                }
            }
        }
        else if (alreadyBound)
        {
            orderMutation = new TradeCompanyMutationResult(
                TradeCompanyMutationStatus.Replayed,
                order.Envelope);
        }
        else
        {
            await DiscardUncommittedBriefAsync(
                published,
                ownership,
                cancellationToken);
            return new DiscordNewPublicationResult(
                Conflict("The Trade order changed before publication completed."),
                published,
                OrderCommitted: false);
        }

        var delivery = await PublishExistingBriefAsync(
            access,
            published.PublicId,
            idempotencyKey,
            installation,
            cancellationToken);
        return new DiscordNewPublicationResult(
            delivery,
            published,
            OrderCommitted: true);
    }

    public async Task<DiscordPublicationRetryResult> RetryFailedAsync(
        TradeCompanyAccessContext access,
        string publicId,
        CancellationToken cancellationToken = default)
    {
        RequireOperator(access);
        ArgumentException.ThrowIfNullOrWhiteSpace(publicId);

        var published = await briefs.LoadAsync(publicId, cancellationToken);
        if (published?.Ownership is not { } ownership ||
            ownership.CompanyId != access.CompanyId)
        {
            return RetryMissing(
                "The commission brief is not bound to the authenticated company.");
        }

        var canonicalOwnership = await companies.ResolvePublicationOwnershipAsync(
            publicId,
            cancellationToken);
        var order = await orders.LoadOrderAsync(
            access,
            ownership.OrderId,
            cancellationToken);
        if (canonicalOwnership != ownership ||
            order == null ||
            !string.Equals(
                order.Order.CommissionPublication?.PublicId,
                publicId,
                StringComparison.Ordinal) ||
            order.Order.CommissionPublication?.Ownership != ownership)
        {
            return RetryConflict(
                "The failed publication is not bound to the current canonical Trade order.");
        }

        if (!TryResolveCanonicalPublicUrl(publicId, out var publicUrl) ||
            !string.Equals(
                order.Order.CommissionPublication?.PublicUrl,
                publicUrl,
                StringComparison.Ordinal))
        {
            return RetryConflict(
                "The failed publication URL no longer matches the canonical public page.");
        }

        var publication = await collaboration.LoadPublicationByPublicIdAsync(
            publicId,
            cancellationToken);
        if (publication == null ||
            publication.CompanyId != access.CompanyId ||
            publication.OrderId != ownership.OrderId ||
            publication.SourceOrderRevision != ownership.OrderRevision)
        {
            return RetryMissing(
                "The failed Discord publication was not found for this company order.");
        }

        if (!options.CanPublishDirectly)
        {
            return RetryConflict("Discord direct publishing is not configured.");
        }

        var installation = await collaboration.ResolveCompanyInstallationAsync(
            access.CompanyId,
            cancellationToken);
        if (installation == null ||
            !installation.OwnsChannel(publication.ChannelId))
        {
            return RetryConflict(
                "The failed publication destination no longer matches the company's ready Discord installation.");
        }

        if (publication.State == DiscordPublicationState.ReconciliationRequired &&
            publication.MessageId == null)
        {
            var search = await discordApi.FindPublicationMessageAsync(
                publication.ChannelId,
                publication.ActionToken,
                publication.PublicId,
                publication.CreatedAt,
                cancellationToken);
            if (!search.Succeeded)
            {
                logger.LogWarning("Discord ambiguous create reconciliation refused: {Check}", search.Error);
                return RetryConflict(search.Error ?? "Discord channel history could not be checked.");
            }
            if (!await collaboration.ResolveAmbiguousCreateAsync(
                publication, search.MessageId, timeProvider.GetUtcNow(), cancellationToken))
            {
                logger.LogWarning("Discord reconciliation_state_changed: publication changed during channel history lookup.");
                return RetryConflict("discord_reconciliation_state_changed: Publication changed during reconciliation; refresh again.");
            }
            if (search.MessageId != null)
            {
                await RefreshOrderAsync(access, publication.OrderId, cancellationToken);
                return new DiscordPublicationRetryResult(DiscordPublicationRetryStatus.Queued,
                    await collaboration.LoadPublicationAsync(publication.PublicationId, cancellationToken));
            }
        }
        var restoredState = ResolvePublicationState(order.Order);
        var claimUrl = await IssueClaimUrlAsync(
            order.Order,
            publicUrl,
            restoredState,
            cancellationToken);
        var projection = await CreateCanonicalProjectionAsync(
            access,
            order.Order,
            order.Envelope.RecordRevision,
            publicUrl,
            claimUrl,
            cancellationToken);
        var payload = CompanyCommissionDiscordMessage.CreatePublication(
            projection,
            publication.ActionToken,
            options.CrafterWorkspaceEnabled);
        var retried = await collaboration.RetryFailedPublicationAsync(
            access.CompanyId,
            publication.PublicationId,
            publicId,
            restoredState,
            JsonSerializer.Serialize(payload, JsonOptions),
            timeProvider.GetUtcNow(),
            cancellationToken);
        if (retried.Success &&
            !string.Equals(
                installation.ResolveChannelId(restoredState, publication.ChannelId),
                publication.ChannelId,
                StringComparison.Ordinal))
        {
            // The commission was claimed, completed, or reopened while delivery was
            // failed; the retried card belongs in the other channel now.
            await RefreshOrderAsync(access, publication.OrderId, cancellationToken);
            return retried with
            {
                Publication = await collaboration.LoadPublicationAsync(
                    publication.PublicationId,
                    cancellationToken) ?? retried.Publication
            };
        }

        return retried;
    }

    public async Task RevokeAsync(
        string publicId,
        CancellationToken cancellationToken = default)
    {
        var publication = await collaboration.LoadPublicationByPublicIdAsync(
            publicId,
            cancellationToken);
        if (publication == null ||
            publication.State == DiscordPublicationState.Revoked)
        {
            return;
        }

        await collaboration.EnqueueProjectionAsync(
            publication.PublicationId,
            DiscordPublicationState.Revoked,
            checked(publication.DesiredProjectionRevision + 1),
            CreateRevokedPayload(),
            timeProvider.GetUtcNow(),
            cancellationToken);
    }

    private static string CreateRevokedPayload() =>
        JsonSerializer.Serialize(
            new
            {
                content = "This commission publication was revoked.",
                embeds = Array.Empty<object>(),
                components = Array.Empty<object>(),
                allowed_mentions = new { parse = Array.Empty<string>() }
            },
            JsonOptions);

    public async Task RefreshOrderAsync(
        TradeCompanyAccessContext access,
        Guid orderId,
        CancellationToken cancellationToken = default)
    {
        var order = await orders.LoadOrderAsync(access, orderId, cancellationToken);
        if (order == null)
        {
            return;
        }

        await RefreshOrderCoreAsync(
            access,
            order.Order,
            order.Envelope.RecordRevision,
            companyRevision: null,
            cancellationToken);
    }

    public async Task<DiscordPublicationReconcileResult> ReconcileAsync(
        TradeCompanyAccessContext access,
        string publicId,
        CancellationToken cancellationToken = default)
    {
        RequireOperator(access);
        ArgumentException.ThrowIfNullOrWhiteSpace(publicId);
        var publication = await collaboration.LoadPublicationByPublicIdAsync(
            publicId,
            cancellationToken);
        if (publication == null || publication.CompanyId != access.CompanyId)
        {
            return new DiscordPublicationReconcileResult(
                DiscordPublicationReconcileStatus.Missing,
                null,
                "The Discord publication was not found for this company.");
        }

        if (publication.State is DiscordPublicationState.Failed or DiscordPublicationState.ReconciliationRequired)
        {
            var retry = await RetryFailedAsync(access, publicId, cancellationToken);
            return new DiscordPublicationReconcileResult(
                retry.Status == DiscordPublicationRetryStatus.Queued
                    ? DiscordPublicationReconcileStatus.Queued : DiscordPublicationReconcileStatus.Conflict,
                retry.Publication, retry.Error);
        }
        var previousRevision = publication.DesiredProjectionRevision;
        try
        {
            await RefreshOrderAsync(access, publication.OrderId, cancellationToken);
        }
        catch (InvalidOperationException exception)
        {
            logger.LogWarning(exception, "Discord projection_reconciliation_refused check failed.");
            return new DiscordPublicationReconcileResult(
                DiscordPublicationReconcileStatus.Conflict, publication,
                $"discord_projection_reconciliation_refused: {exception.Message}");
        }
        var refreshed = await collaboration.LoadPublicationAsync(
            publication.PublicationId,
            cancellationToken);
        if (refreshed == null ||
            refreshed.DesiredProjectionRevision <= previousRevision)
        {
            return new DiscordPublicationReconcileResult(
                DiscordPublicationReconcileStatus.Conflict,
                refreshed,
                "The canonical commission could not produce a newer Discord projection.");
        }

        return new DiscordPublicationReconcileResult(
            DiscordPublicationReconcileStatus.Queued,
            refreshed);
    }

    public Task RefreshCommittedCommissionAsync(
        TradeCompanyAccessContext access,
        HostedCompanyCommissionSnapshot committed,
        CancellationToken cancellationToken = default) =>
        RefreshOrderCoreAsync(
            access,
            committed.Order,
            committed.Envelope.RecordRevision,
            committed.CompanyRevision,
            cancellationToken);

    private async Task RefreshOrderCoreAsync(
        TradeCompanyAccessContext access,
        TradeOrder order,
        CompanyRecordRevision objectRevision,
        CompanyRecordRevision? companyRevision,
        CancellationToken cancellationToken)
    {
        if (objectRevision.Value <= 0 ||
            companyRevision is { Value: <= 0 })
        {
            throw new InvalidOperationException(
                "Discord commission projection requires authoritative hosted revisions.");
        }

        var publication = await collaboration.LoadPublicationByOrderAsync(
            access.CompanyId,
            order.Id,
            cancellationToken);
        if (publication == null)
        {
            return;
        }

        var state = ResolvePublicationState(order);
        var published = await briefs.LoadAsync(publication.PublicId, cancellationToken);
        if (published == null &&
            (state == DiscordPublicationState.Revoked ||
             publication.State == DiscordPublicationState.Revoked))
        {
            // Revoked briefs no longer load. The projection only removes the card, so
            // reconciliation (including format migrations) must not fail on them.
            await collaboration.EnqueueProjectionAsync(
                publication.PublicationId,
                DiscordPublicationState.Revoked,
                checked(publication.DesiredProjectionRevision + 1),
                CreateRevokedPayload(),
                timeProvider.GetUtcNow(),
                cancellationToken);
            return;
        }

        if (published == null)
        {
            throw new InvalidOperationException(
                "An active Discord publication no longer has immutable commission terms.");
        }

        var installation = await collaboration.ResolveCompanyInstallationAsync(
            access.CompanyId,
            cancellationToken);
        if (!TryResolveCanonicalPublicUrl(publication.PublicId, out var publicUrl) ||
            !string.Equals(
                order.CommissionPublication?.PublicUrl,
                publicUrl,
                StringComparison.Ordinal))
        {
            return;
        }

        var claimUrl = await IssueClaimUrlAsync(
            order,
            publicUrl,
            state,
            cancellationToken);
        var projection = await CreateCanonicalProjectionAsync(
            access,
            order,
            objectRevision,
            publicUrl,
            claimUrl,
            cancellationToken);
        var payload = CompanyCommissionDiscordMessage.CreatePublication(
            projection,
            publication.ActionToken,
            options.CrafterWorkspaceEnabled);
        await collaboration.EnqueueProjectionAsync(
            publication.PublicationId,
            state,
            checked(publication.DesiredProjectionRevision + 1),
            JsonSerializer.Serialize(payload, JsonOptions),
            timeProvider.GetUtcNow(),
            installation?.ResolveChannelId(state, publication.ChannelId),
            cancellationToken);
    }

    private async Task<CommittedCompanyCommissionDiscordProjection>
        CreateCanonicalProjectionAsync(
            TradeCompanyAccessContext access,
            TradeOrder order,
            CompanyRecordRevision objectRevision,
            string publicUrl,
            string? claimUrl,
            CancellationToken cancellationToken)
    {
        var commission = order.CompanyCommission ??
            throw new InvalidOperationException(
                "Discord publication requires a canonical company commission.");
        var activity = commission.Activity.LastOrDefault() ??
            throw new InvalidOperationException(
                "Discord publication requires committed commission activity.");
        var profile = await companies.LoadCompanyProfileAsync(access, cancellationToken) ??
            throw new InvalidOperationException(
                "Discord publication requires the canonical company profile.");
        if (!Uri.TryCreate(publicUrl, UriKind.Absolute, out var publicUri) ||
            claimUrl != null && !Uri.TryCreate(claimUrl, UriKind.Absolute, out _))
        {
            throw new InvalidOperationException(
                "Discord publication requires canonical public URLs.");
        }

        return new CommittedCompanyCommissionDiscordProjection(
            access.CompanyId,
            CompanyCommissionProjectionService.CreatePublicBrief(order, profile.Name),
            objectRevision,
            activity.EventId,
            activity.CommissionRevision,
            activity.Kind,
            activity.CreatedAtUtc,
            activity.Comment ?? activity.Kind.ToString(),
            publicUri,
            claimUrl == null ? null : new Uri(claimUrl, UriKind.Absolute));
    }

    private async Task<string?> IssueClaimUrlAsync(
        TradeOrder order,
        string publicUrl,
        DiscordPublicationState state,
        CancellationToken cancellationToken)
        => (await IssueClaimLinkAsync(
            order,
            publicUrl,
            state,
            cancellationToken))?.ClaimUrl.AbsoluteUri;

    Task<DiscordInteractionClaimLink?>
        IDiscordInteractionClaimLinkIssuer.IssueInteractionClaimLinkAsync(
            DiscordPublicationRecord publication,
            CancellationToken cancellationToken) =>
        IssueInteractionClaimLinkAsync(publication, cancellationToken);

    private async Task<DiscordInteractionClaimLink?> IssueInteractionClaimLinkAsync(
        DiscordPublicationRecord publication,
        CancellationToken cancellationToken = default)
    {
        if (publication.State != DiscordPublicationState.Open)
        {
            return null;
        }

        var ownership = await companies.ResolvePublicationOwnershipAsync(
            publication.PublicId,
            cancellationToken);
        if (ownership == null ||
            ownership.CompanyId != publication.CompanyId ||
            ownership.OrderId != publication.OrderId)
        {
            return null;
        }

        var access = await companies.ResolvePublicAccessAsync(
            ownership,
            publication.PublicId,
            cancellationToken);
        var order = access == null
            ? null
            : await orders.LoadOrderAsync(
                access,
                publication.OrderId,
                cancellationToken);
        if (order == null ||
            ResolvePublicationState(order.Order) != DiscordPublicationState.Open ||
            !TryResolveCanonicalPublicUrl(publication.PublicId, out var publicUrl))
        {
            return null;
        }

        return await IssueClaimLinkAsync(
            order.Order,
            publicUrl,
            DiscordPublicationState.Open,
            cancellationToken);
    }

    private async Task<DiscordInteractionClaimLink?> IssueClaimLinkAsync(
        TradeOrder order,
        string publicUrl,
        DiscordPublicationState state,
        CancellationToken cancellationToken)
    {
        var commission = order.CompanyCommission;
        if (state != DiscordPublicationState.Open ||
            commission == null ||
            commission.PublicMetadata.IsTestFixture ||
            commission.ActiveClaim != null ||
            commission.ActiveClaimCapabilityRevision <= 0 ||
            commission.PublicMetadata.ViewState !=
                CompanyCommissionPublicViewState.Published ||
            !string.Equals(
                commission.PublicMetadata.PublicBriefId,
                order.CommissionPublication?.PublicId,
                StringComparison.Ordinal) ||
            !string.Equals(
                commission.PublicMetadata.PublicUrl,
                publicUrl,
                StringComparison.Ordinal))
        {
            return null;
        }

        var issued = await capabilities.IssueAsync(
            commission.CompanyId,
            commission.CommissionId,
            commission.PublicMetadata.PublicBriefId,
            CompanyCommissionCapabilityKind.Claim,
            grantId: null,
            commission.ActiveClaimCapabilityRevision,
            timeProvider.GetUtcNow().UtcDateTime,
            cancellationToken);
        return new DiscordInteractionClaimLink(
            new Uri(SqliteCompanyCommissionCapabilityStore.BuildFragmentUrl(
                publicUrl,
                "claim",
                issued.PlaintextToken)),
            issued.Resolution.CapabilityId,
            issued.Resolution.CapabilityRevision);
    }

    private async Task DiscardUncommittedBriefAsync(
        PublishedCommissionBrief published,
        TradeCompanyPublicationOwnership ownership,
        CancellationToken cancellationToken)
    {
        if (!await briefs.DiscardCompanyOwnedAsync(
                published.PublicId,
                ownership,
                cancellationToken))
        {
            await briefs.RevokeCompanyOwnedAsync(
                published.PublicId,
                ownership.CompanyId,
                cancellationToken);
        }
    }

    internal static DiscordPublicationState ResolvePublicationState(TradeOrder order)
    {
        if (order.CommissionPublication?.RevokedAtUtc != null)
        {
            return DiscordPublicationState.Revoked;
        }

        if (order.Status is TradeOrderStatus.Canceled or
            TradeOrderStatus.ResolutionRequired)
        {
            return DiscordPublicationState.Suppressed;
        }

        if (order.Status == TradeOrderStatus.Completed)
        {
            return DiscordPublicationState.Closed;
        }

        if (order.CompanyCommission?.PublicMetadata.IsTestFixture == true)
        {
            return DiscordPublicationState.TestFixture;
        }

        // A commission is assigned only through an active claim, the same signal the
        // Discord card renders from. Orders without a company commission cannot be
        // projected to Discord, so they keep the stored-crafter fallback.
        var isAssigned = order.CompanyCommission is { } commission
            ? commission.ActiveClaim != null
            : order.AssignedCrafterId.HasValue;
        return isAssigned
            ? DiscordPublicationState.Assigned
            : DiscordPublicationState.Open;
    }

    private static void RequireOperator(TradeCompanyAccessContext access)
    {
        if (access.GrantId == Guid.Empty ||
            access.Role is not (TradeCompanyRole.Operator or TradeCompanyRole.Owner))
        {
            throw new UnauthorizedAccessException(
                "Direct Discord publication requires a company operator.");
        }
    }

    private static DiscordDirectPublicationResult Conflict(string error) =>
        new(DiscordPublicationCreateStatus.Conflict, null, error);

    private static DiscordNewPublicationResult NewPublicationConflict(string error) =>
        new(Conflict(error), null);

    private static DiscordPublicationRetryResult RetryConflict(string error) =>
        new(DiscordPublicationRetryStatus.Conflict, null, error);

    private static DiscordPublicationRetryResult RetryMissing(string error) =>
        new(DiscordPublicationRetryStatus.Missing, null, error);

    private bool TryResolveCanonicalPublicUrl(string publicId, out string publicUrl)
    {
        publicUrl = string.Empty;
        if (!commissionBriefOptions.TryBuildPublicUrl(publicId, out var canonicalUrl) ||
            !options.TryBuildCommissionUrl(publicId, out var discordUrl) ||
            !string.Equals(canonicalUrl, discordUrl, StringComparison.Ordinal))
        {
            return false;
        }

        publicUrl = canonicalUrl;
        return true;
    }
}
