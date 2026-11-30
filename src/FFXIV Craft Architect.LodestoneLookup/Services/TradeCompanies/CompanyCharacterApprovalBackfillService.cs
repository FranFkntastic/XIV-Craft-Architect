using System.Text.Json;
using FFXIV_Craft_Architect.Core.Models;
using FFXIV_Craft_Architect.LodestoneLookup.Services.ProfileHosting;

namespace FFXIV_Craft_Architect.LodestoneLookup.Services.TradeCompanies;

public sealed record CharacterApprovalBackfillEvidence(
    string Source,
    Guid AccountProfileId,
    Guid CrafterId,
    string? ApprovedBy,
    string? Reference);

public sealed record CharacterApprovalBackfillApproval(
    Guid AccountProfileId,
    string LodestoneCharacterId,
    Guid CrafterId,
    IReadOnlyList<string> Sources,
    IReadOnlyList<CharacterApprovalBackfillEvidence> Evidence,
    string Status,
    string? Error = null);

public sealed record CharacterApprovalBackfillConflict(
    string LodestoneCharacterId,
    Guid? ApprovedAccountProfileId,
    IReadOnlyList<CharacterApprovalBackfillEvidence> Evidence,
    string Reason);

public sealed record CharacterApprovalBackfillSkip(
    string Source,
    Guid AccountProfileId,
    Guid? CrafterId,
    string? LodestoneCharacterId,
    string? Reference,
    string Reason);

public sealed record CharacterApprovalBackfillCompany(
    Guid CompanyId,
    string Status,
    IReadOnlyList<CharacterApprovalBackfillApproval> Approvals,
    IReadOnlyList<CharacterApprovalBackfillConflict> Conflicts,
    IReadOnlyList<CharacterApprovalBackfillSkip> Skipped,
    int AutoClearedClaimsIgnored,
    int CommittedDiscordClaimBindingsIgnored);

public sealed record CharacterApprovalBackfillReport(
    bool DryRun,
    IReadOnlyList<string> Backups,
    int Planned,
    int Created,
    int AlreadyApproved,
    int Failed,
    int Conflicts,
    int Skipped,
    IReadOnlyList<CharacterApprovalBackfillCompany> Companies);

/// <summary>
/// One-time, operator-run reconstruction of character approvals from history that
/// shows a commissioner approved an account as a character: a hosted commission whose
/// account-bound claim was confirmed by a commissioner, a recorded
/// confirmed-claim-reuse binding, or a current operator-confirmed binding. A committed
/// Discord claim alone proves nothing and never produces an approval. A character two
/// accounts would be approved for is left for a person to decide. Dry run by default;
/// rerunning after apply creates nothing.
/// </summary>
public sealed class CompanyCharacterApprovalBackfillService(
    TradeMembershipOptions membershipOptions,
    SqliteProfileHostStore profiles,
    SqliteMembershipStore memberships,
    ILogger<CompanyCharacterApprovalBackfillService> logger)
{
    public const string SourceConfirmedCommission = "confirmed_commission";
    public const string SourceConfirmedClaimReuseBinding = "confirmed_claim_reuse_binding";
    public const string SourceOperatorConfirmedBinding = "operator_confirmed_binding";
    public const string BackfillActor = "character-approval-backfill";
    private const string AutoClearedMarker = "existing-company-crafter";

    private static readonly JsonSerializerOptions ReadOptions = ProfileSyncJson.CreateOptions();
    private static readonly string[] SourcePrecedence =
    [
        SourceConfirmedCommission,
        SourceOperatorConfirmedBinding,
        SourceConfirmedClaimReuseBinding
    ];

    private readonly CompanyHostProfileResolver hosts = new(profiles);

    public async Task<CharacterApprovalBackfillReport> RunAsync(
        bool dryRun,
        CancellationToken cancellationToken)
    {
        var backups = new List<string>();
        var companies = new List<CharacterApprovalBackfillCompany>();
        foreach (var host in (await hosts.LoadAllAsync(cancellationToken)).Values
                     .OrderBy(item => item.CompanyId.Value))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (host.Status != CompanyHostProfileStatus.Resolved)
            {
                companies.Add(Empty(host.CompanyId, host.Status == CompanyHostProfileStatus.Ambiguous
                    ? "host_profile_ambiguous"
                    : "host_profile_missing"));
                continue;
            }
            if (await memberships.IsCompanyRetiredAsync(host.CompanyId, cancellationToken))
            {
                companies.Add(Empty(host.CompanyId, "retired"));
                continue;
            }

            var plan = await PlanCompanyAsync(host.CompanyId, host.ProfileId!, cancellationToken);
            if (dryRun || plan.Approvals.All(item => item.Status != "planned"))
            {
                companies.Add(plan);
                continue;
            }

            if (backups.Count == 0 &&
                await SqliteDatabaseBackup.CreateAsync(
                    membershipOptions.DatabasePath,
                    "pre-character-approval-backfill",
                    cancellationToken) is { } backup)
            {
                backups.Add(backup);
                logger.LogInformation(
                    "Character approval backfill backed up {DatabasePath} to {BackupPath}.",
                    membershipOptions.DatabasePath,
                    backup);
            }
            companies.Add(await ApplyAsync(plan, cancellationToken));
        }

        var approvals = companies.SelectMany(item => item.Approvals).ToArray();
        var report = new CharacterApprovalBackfillReport(
            dryRun,
            backups,
            approvals.Count(item => item.Status == "planned"),
            approvals.Count(item => item.Status == "created"),
            approvals.Count(item => item.Status == "already_approved"),
            approvals.Count(item => item.Status is "failed" or "conflict"),
            companies.Sum(item => item.Conflicts.Count),
            companies.Sum(item => item.Skipped.Count),
            companies);
        logger.LogInformation(
            "Character approval backfill {Mode}: {Planned} planned, {Created} created, {AlreadyApproved} already approved, {Failed} failed, {Conflicts} conflicts, {Skipped} skipped.",
            dryRun ? "dry run" : "apply",
            report.Planned,
            report.Created,
            report.AlreadyApproved,
            report.Failed,
            report.Conflicts,
            report.Skipped);
        return report;
    }

    private async Task<CharacterApprovalBackfillCompany> PlanCompanyAsync(
        CompanyId companyId,
        string hostProfileId,
        CancellationToken cancellationToken)
    {
        var live = (await hosts.LoadCraftersAsync(hostProfileId, companyId, cancellationToken))
            .ToDictionary(item => item.Crafter.Id, item => item.Crafter);
        var merges = (await memberships.LoadCrafterMergeReceiptsAsync(companyId, cancellationToken))
            .GroupBy(item => item.LoserCrafterId)
            .ToDictionary(group => group.Key, group => group.Last().SurvivorCrafterId);
        var skipped = new List<CharacterApprovalBackfillSkip>();
        var raw = new List<(CharacterApprovalBackfillEvidence Evidence, string? Lodestone)>();
        var autoCleared = 0;

        // (a) Hosted commissions whose account-bound claim a commissioner confirmed.
        var orders = (await profiles.LoadProfileObjectsAsync(
                hostProfileId,
                ProfileSyncCollections.TradeOrders,
                cancellationToken))
            .Select(item => (item.Object.ObjectId, item.Object.PayloadJson))
            .Concat((await profiles.LoadAllDeepArchivedOrdersAsync(hostProfileId, cancellationToken))
                .Select(item => (item.ObjectId, item.PayloadJson)));
        foreach (var (objectId, payload) in orders)
        {
            TradeOrder? order;
            try
            {
                order = JsonSerializer.Deserialize<TradeOrder>(payload, ReadOptions);
            }
            catch (JsonException)
            {
                continue;
            }
            var commission = order?.CompanyCommission;
            if (order == null || commission?.CompanyId != companyId || commission.CommissionId != order.Id ||
                !string.Equals(objectId, order.Id.ToString("D"), StringComparison.OrdinalIgnoreCase) ||
                commission.ActiveClaim?.AccountEvidence is not { } evidence ||
                commission.Gates.Identity is not { State: CompanyCommissionClearanceState.Satisfied } identity)
            {
                continue;
            }
            var actor = identity.ConfirmedByActorId?.Trim();
            if (string.IsNullOrEmpty(actor) ||
                string.Equals(actor, AutoClearedMarker, StringComparison.Ordinal) ||
                actor.StartsWith("account-profile:", StringComparison.Ordinal) ||
                actor.StartsWith("hosted-migration", StringComparison.Ordinal))
            {
                autoCleared++;
                continue;
            }
            var reference = $"commission {order.Id:D} claim {commission.ActiveClaim.ClaimId:D}";
            var lodestone = SqliteMembershipStore.NormalizeApprovalLodestoneId(identity.LodestoneCharacterId);
            if (commission.ActiveClaim.CrafterId is not { } crafterId || crafterId == Guid.Empty)
            {
                skipped.Add(new(SourceConfirmedCommission, evidence.ProfileId, null, lodestone, reference, "claim_has_no_crafter"));
                continue;
            }
            if (lodestone == null)
            {
                skipped.Add(new(SourceConfirmedCommission, evidence.ProfileId, crafterId, null, reference, "no_lodestone_character"));
                continue;
            }
            raw.Add((new(SourceConfirmedCommission, evidence.ProfileId, crafterId, actor, reference), lodestone));
        }

        // (b) Every recorded confirmed-claim-reuse binding, even one since replaced.
        foreach (var binding in await memberships.LoadCrafterBindingHistoryAsync(
                     companyId,
                     CrafterAccountBindingEvidence.ConfirmedClaimReuse,
                     cancellationToken))
        {
            raw.Add((new(
                SourceConfirmedClaimReuseBinding,
                binding.AccountProfileId,
                binding.LegacyCrafterId,
                null,
                $"binding event at {binding.CreatedAtUtc:O}"), null));
        }

        // (c) Current operator-confirmed bindings. Committed Discord claims are ignored.
        var currentBindings = await memberships.LoadCrafterBindingsAsync(companyId, cancellationToken);
        foreach (var binding in currentBindings.Where(item =>
                     item.Evidence == CrafterAccountBindingEvidence.OperatorConfirmed))
        {
            raw.Add((new(
                SourceOperatorConfirmedBinding,
                binding.AccountProfileId,
                binding.LegacyCrafterId,
                binding.ActorProfileId is { } actor ? $"account-profile:{actor:D}" : null,
                binding.ActorProfileId is null ? "current binding" : "current binding set by an operator"), null));
        }
        var discordOnly = currentBindings.Count(item =>
            item.Evidence == CrafterAccountBindingEvidence.CommittedDiscordClaim);

        // Resolve every piece of evidence to a live crafter and its exact character.
        var missing = raw
            .Select(item => Follow(item.Evidence.CrafterId, merges))
            .Where(id => !live.ContainsKey(id))
            .Distinct()
            .ToArray();
        var tombstoned = await LoadTombstonedCrafterIdsAsync(hostProfileId, missing, cancellationToken);
        var resolved = new List<(CharacterApprovalBackfillEvidence Evidence, string Lodestone, TradeCrafterProfile Crafter)>();
        foreach (var (evidence, gateLodestone) in raw)
        {
            var crafterId = Follow(evidence.CrafterId, merges);
            var item = evidence with { CrafterId = crafterId };
            if (item.AccountProfileId == Guid.Empty)
            {
                skipped.Add(Skip(item, gateLodestone, "account_missing"));
                continue;
            }
            if (!live.TryGetValue(crafterId, out var crafter))
            {
                skipped.Add(Skip(item, gateLodestone, tombstoned.Contains(crafterId) ? "crafter_tombstoned" : "crafter_missing"));
                continue;
            }
            var crafterLodestone = SqliteMembershipStore.NormalizeApprovalLodestoneId(crafter.LodestoneCharacterId);
            if (crafterLodestone == null)
            {
                skipped.Add(Skip(item, gateLodestone, "crafter_has_no_lodestone_character"));
                continue;
            }
            if (gateLodestone != null && !string.Equals(gateLodestone, crafterLodestone, StringComparison.Ordinal))
            {
                skipped.Add(Skip(item, gateLodestone, $"crafter_lodestone_mismatch:{crafterLodestone}"));
                continue;
            }
            resolved.Add((item, crafterLodestone, crafter));
        }

        var existing = (await memberships.LoadActiveCharacterApprovalsAsync(companyId, cancellationToken))
            .ToDictionary(item => item.LodestoneCharacterId, StringComparer.Ordinal);
        var approvals = new List<CharacterApprovalBackfillApproval>();
        var conflicts = new List<CharacterApprovalBackfillConflict>();
        foreach (var group in resolved
                     .GroupBy(item => item.Lodestone, StringComparer.Ordinal)
                     .OrderBy(group => group.Key, StringComparer.Ordinal))
        {
            var evidence = group.Select(item => item.Evidence).ToArray();
            var accounts = evidence.Select(item => item.AccountProfileId).Distinct().ToArray();
            existing.TryGetValue(group.Key, out var current);
            if (accounts.Length > 1)
            {
                conflicts.Add(new(group.Key, current?.AccountProfileId, evidence, "history_names_different_accounts"));
                continue;
            }
            if (current != null && current.AccountProfileId != accounts[0])
            {
                conflicts.Add(new(group.Key, current.AccountProfileId, evidence, "approved_for_different_account"));
                continue;
            }

            var chosen = group
                .OrderBy(item => Array.IndexOf(SourcePrecedence, item.Evidence.Source))
                .ThenBy(item => item.Crafter.CreatedAtUtc)
                .ThenBy(item => item.Crafter.Id)
                .First();
            approvals.Add(new(
                accounts[0],
                group.Key,
                current?.CrafterId ?? chosen.Crafter.Id,
                evidence.Select(item => item.Source).Distinct().OrderBy(item => Array.IndexOf(SourcePrecedence, item)).ToArray(),
                evidence,
                current != null ? "already_approved" : "planned"));
        }

        return new CharacterApprovalBackfillCompany(
            companyId.Value,
            "planned",
            approvals,
            conflicts,
            skipped,
            autoCleared,
            discordOnly);
    }

    private async Task<CharacterApprovalBackfillCompany> ApplyAsync(
        CharacterApprovalBackfillCompany plan,
        CancellationToken cancellationToken)
    {
        var companyId = new CompanyId(plan.CompanyId);
        var applied = new List<CharacterApprovalBackfillApproval>();
        foreach (var approval in plan.Approvals)
        {
            if (approval.Status != "planned")
            {
                applied.Add(approval);
                continue;
            }
            try
            {
                var result = await memberships.RecordCharacterApprovalAsync(
                    companyId,
                    approval.AccountProfileId,
                    approval.LodestoneCharacterId,
                    approval.CrafterId,
                    ApprovingActor(approval),
                    CharacterApprovalSource.Backfill,
                    cancellationToken);
                applied.Add(approval with
                {
                    Status = result.Status switch
                    {
                        CharacterApprovalMutationStatus.Applied => "created",
                        CharacterApprovalMutationStatus.Replayed => "already_approved",
                        _ => "conflict"
                    },
                    Error = result.Status == CharacterApprovalMutationStatus.Conflict
                        ? $"approved for account {result.Approval?.AccountProfileId:D}"
                        : null
                });
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                logger.LogWarning(
                    exception,
                    "Character approval backfill failed for company {CompanyId}, account {AccountProfileId}, Lodestone {LodestoneCharacterId}, crafter {CrafterId}.",
                    plan.CompanyId,
                    approval.AccountProfileId,
                    approval.LodestoneCharacterId,
                    approval.CrafterId);
                applied.Add(approval with { Status = "failed", Error = exception.Message });
            }
        }
        return plan with { Status = "applied", Approvals = applied };
    }

    // The commissioner or operator the strongest evidence names, otherwise the backfill.
    private static string ApprovingActor(CharacterApprovalBackfillApproval approval) =>
        approval.Evidence
            .OrderBy(item => Array.IndexOf(SourcePrecedence, item.Source))
            .Select(item => item.ApprovedBy)
            .FirstOrDefault(actor => !string.IsNullOrWhiteSpace(actor)) ?? BackfillActor;

    private async Task<IReadOnlySet<Guid>> LoadTombstonedCrafterIdsAsync(
        string hostProfileId,
        IReadOnlyList<Guid> crafterIds,
        CancellationToken cancellationToken)
    {
        var tombstoned = new HashSet<Guid>();
        foreach (var batch in crafterIds.Chunk(50))
        {
            foreach (var item in await profiles.LoadProfileObjectsAsync(
                         hostProfileId,
                         ProfileSyncCollections.TradeCrafters,
                         batch.Select(id => id.ToString("D")).ToArray(),
                         cancellationToken))
            {
                if (item.Object.Deleted && Guid.TryParse(item.Object.ObjectId, out var id))
                {
                    tombstoned.Add(id);
                }
            }
        }
        return tombstoned;
    }

    private static Guid Follow(Guid crafterId, IReadOnlyDictionary<Guid, Guid> merges)
    {
        for (var hop = 0; hop < 16 && merges.TryGetValue(crafterId, out var survivor); hop++)
        {
            crafterId = survivor;
        }
        return crafterId;
    }

    private static CharacterApprovalBackfillSkip Skip(
        CharacterApprovalBackfillEvidence evidence,
        string? lodestone,
        string reason) =>
        new(evidence.Source, evidence.AccountProfileId, evidence.CrafterId, lodestone, evidence.Reference, reason);

    private static CharacterApprovalBackfillCompany Empty(CompanyId companyId, string status) =>
        new(companyId.Value, status, [], [], [], 0, 0);
}
