using FFXIV_Craft_Architect.Core.Models;
using FFXIV_Craft_Architect.LodestoneLookup.Services.ProfileHosting;

namespace FFXIV_Craft_Architect.LodestoneLookup.Services.TradeCompanies;

public sealed record AccountClaimProjectionRow(
    Guid AccountProfileId,
    Guid CompanyId,
    Guid CommissionId,
    Guid ClaimId);

public sealed record AccountClaimProjectionReport(
    bool DryRun,
    int CompaniesScanned,
    int ActiveClaims,
    int ExpectedRows,
    int UnchangedRows,
    IReadOnlyList<AccountClaimProjectionRow> Added,
    IReadOnlyList<AccountClaimProjectionRow> Removed,
    int SkippedNewerCommissions = 0);

/// <summary>
/// Maintains the account→claims lookup the Crafter hub uses to find an account's claims
/// in companies it has no other relationship with. The lookup is derived from canonical
/// commissions only: every committed commission command rewrites that commission's
/// owners, and <see cref="RebuildAsync"/> recomputes the whole table. Readers still check
/// the canonical claim, so a stale row can hide nothing and grant nothing.
/// </summary>
public sealed class AccountClaimProjectionService(
    SqliteMembershipStore memberships,
    SqliteProfileHostStore profiles,
    CompanyHubService hubs,
    ILogger<AccountClaimProjectionService> logger)
{
    /// <summary>
    /// Bumped whenever owner resolution or the stored shape changes, so hosts rebuild the
    /// lookup on start.
    /// 2: legacy claims resolve through their committed Discord claim contact.
    /// 3: each commission records the canonical revision it was projected at.
    /// 4: owners come only from account evidence or the account a claim names directly.
    /// </summary>
    public const int ProjectionVersion = 4;

    public async Task ProjectAsync(
        CompanyId companyId,
        TradeOrder order,
        CancellationToken cancellationToken = default)
    {
        var claim = order.CompanyCommission?.ActiveClaim;
        var owners = claim == null
            ? []
            : (await ResolveOwnersAsync(claim, cancellationToken))
                .Select(account => new AccountCommissionClaimOwner(
                    account,
                    claim.ClaimId,
                    new DateTimeOffset(DateTime.SpecifyKind(claim.ClaimedAtUtc, DateTimeKind.Utc))))
                .ToArray();
        var revision = CommissionRevision(order);
        if (!await memberships.SetCommissionClaimOwnersAsync(
                companyId,
                order.Id,
                revision,
                owners,
                cancellationToken))
        {
            logger.LogDebug(
                "Account claim projection for company {CompanyId} commission {CommissionId} at revision {Revision} was older than the stored projection and was ignored.",
                companyId,
                order.Id,
                revision);
        }
    }

    // The canonical commission revision the order reflects (its latest activity event).
    private static long CommissionRevision(TradeOrder order) =>
        order.CompanyCommission?.Activity.LastOrDefault()?.CommissionRevision ?? 0;

    public async Task<AccountClaimProjectionReport> RebuildAsync(
        bool dryRun,
        CancellationToken cancellationToken = default)
    {
        // Live commits after this instant are newer than the snapshot below and win.
        var snapshotStartedAtUtc = DateTimeOffset.UtcNow;
        var directory = await hubs.LoadCommissionDirectoryAsync(cancellationToken);
        var expected = new List<AccountCommissionClaim>();
        var revisions = new Dictionary<(CompanyId CompanyId, Guid CommissionId), long>();
        var activeClaims = 0;
        foreach (var company in directory)
        {
            foreach (var order in company.Orders)
            {
                if (order.CompanyCommission != null)
                {
                    revisions[(company.CompanyId, order.Id)] = CommissionRevision(order);
                }
                var claim = order.CompanyCommission?.ActiveClaim;
                if (claim == null)
                {
                    continue;
                }
                activeClaims++;
                foreach (var account in await ResolveOwnersAsync(claim, cancellationToken))
                {
                    expected.Add(new AccountCommissionClaim(
                        account,
                        company.CompanyId,
                        order.Id,
                        claim.ClaimId,
                        new DateTimeOffset(DateTime.SpecifyKind(claim.ClaimedAtUtc, DateTimeKind.Utc))));
                }
            }
        }

        var current = await memberships.LoadAllAccountCommissionClaimsAsync(cancellationToken);
        var expectedKeys = expected.Select(Key).ToHashSet();
        var currentKeys = current.Select(Key).ToHashSet();
        var added = expected.Where(item => !currentKeys.Contains(Key(item))).Select(ToRow).ToArray();
        var removed = current.Where(item => !expectedKeys.Contains(Key(item))).Select(ToRow).ToArray();
        var skipped = 0;
        if (!dryRun)
        {
            var applied = await memberships.ApplyAccountCommissionClaimRebuildAsync(
                expected,
                revisions,
                snapshotStartedAtUtc,
                ProjectionVersion,
                cancellationToken);
            skipped = applied.SkippedCommissions;
            logger.LogInformation(
                "Account claim lookup rebuilt (v{Version}): {Added} added, {Removed} removed, {Skipped} newer commissions kept, {Expected} rows expected.",
                ProjectionVersion,
                applied.AddedRows,
                applied.RemovedRows,
                applied.SkippedCommissions,
                expected.Count);
        }

        return new AccountClaimProjectionReport(
            dryRun,
            directory.Count,
            activeClaims,
            expected.Count,
            expected.Count - added.Length,
            added,
            removed,
            skipped);
    }

    // Mirrors ClaimOwnership: committed account evidence is authoritative; a claim without
    // it belongs to an account it names directly as crafter or claimant character. The
    // canonical check on read still decides access.
    private async Task<IReadOnlyList<Guid>> ResolveOwnersAsync(
        CompanyCommissionClaim claim,
        CancellationToken cancellationToken)
    {
        if (claim.AccountEvidence is { } evidence)
        {
            return evidence.ProfileId == Guid.Empty ? [] : [evidence.ProfileId];
        }

        var owners = new List<Guid>();
        foreach (var accountId in new[] { claim.CrafterId, claim.ClaimantCharacterId }
                     .Where(id => id is { } value && value != Guid.Empty)
                     .Select(id => id!.Value)
                     .Distinct())
        {
            if (await profiles.LoadProfileAsync(accountId.ToString("D"), cancellationToken) != null)
            {
                owners.Add(accountId);
            }
        }
        return owners;
    }

    private static (Guid, Guid, Guid, Guid) Key(AccountCommissionClaim item) =>
        (item.AccountProfileId, item.CompanyId.Value, item.CommissionId, item.ClaimId);

    private static AccountClaimProjectionRow ToRow(AccountCommissionClaim item) =>
        new(item.AccountProfileId, item.CompanyId.Value, item.CommissionId, item.ClaimId);
}

public sealed class AccountClaimProjectionPostCommitSink(
    AccountClaimProjectionService projection) : ICompanyCommissionPostCommitSink
{
    public Task OnCommittedAsync(
        TradeCompanyAccessContext access,
        HostedCompanyCommissionSnapshot committed,
        CompanyCommissionActivityEvent activity,
        CancellationToken cancellationToken) =>
        projection.ProjectAsync(access.CompanyId, committed.Order, cancellationToken);
}

/// <summary>
/// Backfills the account→claims lookup when the host starts with an empty lookup or one
/// built by an older projection version.
/// </summary>
public sealed class AccountClaimProjectionBackfillHostedService(
    ProfileHostOptions options,
    SqliteMembershipStore memberships,
    AccountClaimProjectionService projection,
    ILogger<AccountClaimProjectionBackfillHostedService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Enabled)
        {
            return;
        }

        try
        {
            var version = await memberships.LoadAccountCommissionClaimProjectionVersionAsync(stoppingToken);
            var populated = await memberships.HasAccountCommissionClaimsAsync(stoppingToken);
            if (populated && version >= AccountClaimProjectionService.ProjectionVersion)
            {
                logger.LogInformation(
                    "Account claim lookup is current (v{Version}); startup backfill skipped.",
                    version);
                return;
            }

            var report = await projection.RebuildAsync(dryRun: false, stoppingToken);
            logger.LogInformation(
                "Account claim lookup startup backfill (stored v{StoredVersion}, empty {Empty}): {Companies} companies, {ActiveClaims} active claims, {Added} added, {Removed} removed, {Skipped} newer commissions kept, {Expected} rows expected.",
                version?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "none",
                !populated,
                report.CompaniesScanned,
                report.ActiveClaims,
                report.Added.Count,
                report.Removed.Count,
                report.SkippedNewerCommissions,
                report.ExpectedRows);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogError(exception, "Account claim lookup startup backfill failed; it retries on the next start.");
        }
    }
}
