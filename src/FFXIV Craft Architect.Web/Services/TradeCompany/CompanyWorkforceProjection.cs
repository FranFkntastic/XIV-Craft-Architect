using FFXIV_Craft_Architect.Core.Models;

namespace FFXIV_Craft_Architect.Web.Services.TradeCompany;

public enum CompanyWorkforceRelationship
{
    Owner,
    Operator,
    Crafter,
    Requested,
    Invited,
    Contractor,
    // A roster crafter that no account claims: no approval and no member points at it.
    NoAccount
}

public enum CompanyWorkforceAccess
{
    Active,
    Pending,
    None
}

public enum CompanyWorkforceFilter
{
    Everyone,
    Members,
    Contractors
}

/// <summary>
/// Hosted membership facts available to the viewer. Administrative collections stay null
/// for viewers who may not load them (crafter-role members, local-only companies) or when
/// the load failed; a null <see cref="Approvals"/> means "unknown", never "none".
/// </summary>
public sealed record CompanyWorkforceHostedFacts(
    IReadOnlyList<CompanyMember>? Members = null,
    IReadOnlyList<CompanyHubRosterMember>? HubRoster = null,
    IReadOnlyList<CompanyMembership>? Requests = null,
    IReadOnlyList<CompanyMembershipInvitation>? Invitations = null,
    LegacyCrafterMigration? Migration = null,
    IReadOnlyList<CompanyCrafterBinding>? Bindings = null,
    IReadOnlyList<CompanyCharacterApprovalView>? Approvals = null);

public sealed record CompanyWorkforceRow(
    string Key,
    string DisplayName,
    string? Secondary,
    CompanyWorkforceRelationship Relationship,
    CompanyWorkforceAccess Access,
    Guid? AccountProfileId,
    CompanyMember? Member,
    CompanyMembership? Request,
    CompanyMembershipInvitation? Invitation,
    IReadOnlyList<Guid> RecordIds,
    IReadOnlyList<TradeOrder> ActiveOrders,
    int CommissionCount,
    string? AvatarUrl)
{
    /// <summary>The person's active approvals, main character first.</summary>
    public IReadOnlyList<CompanyCharacterApprovalView> Approvals { get; init; } = [];

    public string? AccountDisplayName { get; init; }

    public bool HasCharacterProfile => RecordIds.Count > 0;

    public bool IsMemberSide => Relationship is
        CompanyWorkforceRelationship.Owner or
        CompanyWorkforceRelationship.Operator or
        CompanyWorkforceRelationship.Crafter or
        CompanyWorkforceRelationship.Requested;

    public bool IsFreelancer => Relationship is
        CompanyWorkforceRelationship.Contractor or
        CompanyWorkforceRelationship.Invited;

    public bool IsUnlinked => Relationship == CompanyWorkforceRelationship.NoAccount;

    public bool Matches(CompanyWorkforceFilter filter) => filter switch
    {
        CompanyWorkforceFilter.Members => IsMemberSide,
        CompanyWorkforceFilter.Contractors => IsFreelancer,
        _ => true
    };
}

/// <summary>
/// Projects memberships, character approvals, company crafter records, account bindings and
/// invitations into one row per person. A person is an account that is a member/requester or
/// holds an active character approval; every crafter record their approvals (and, for members,
/// their bindings) point at folds into that one row. Each crafter record belongs to at most one row.
/// </summary>
public static class CompanyWorkforceProjection
{
    public static IReadOnlyList<CompanyWorkforceRow> Build(
        IReadOnlyList<TradeCrafterProfile> roster,
        IReadOnlyList<TradeOrder> orders,
        CompanyWorkforceHostedFacts? hosted)
    {
        hosted ??= new CompanyWorkforceHostedFacts();
        // Administrators read bindings from the migration view; members get the narrow pair list.
        var bindings = hosted.Migration?.Bindings
                           .Select(item => new CompanyCrafterBinding(item.LegacyCrafterId, item.AccountProfileId))
                           .ToArray()
                       ?? hosted.Bindings
                       ?? [];
        var candidates = hosted.Migration?.LegacyCrafters ?? [];
        var requests = hosted.Requests ?? [];
        var activeInvitations = (hosted.Invitations ?? [])
            .Where(invitation => invitation.State == "active")
            .ToArray();
        var recordsById = roster
            .GroupBy(crafter => crafter.Id)
            .ToDictionary(group => group.Key, group => group.First());
        var candidatesById = candidates
            .GroupBy(candidate => candidate.LegacyCrafterId)
            .ToDictionary(group => group.Key, group => group.First());
        var approvalsKnown = hosted.Approvals != null;
        var approvals = (hosted.Approvals ?? [])
            .Where(approval => approval.IsActive)
            .GroupBy(approval => approval.ApprovalId)
            .Select(group => group.First())
            .OrderBy(approval => approval.ApprovedAtUtc)
            .ThenBy(approval => approval.ApprovalId)
            .ToArray();
        var commissionsByAssignee = orders
            .Where(order => order.AssignedCrafterId.HasValue)
            .GroupBy(order => order.AssignedCrafterId!.Value)
            .ToDictionary(group => group.Key, group => group.Count());

        // A record named by approvals of two accounts belongs to the earliest approval's account.
        var approvalOwnerByRecord = new Dictionary<Guid, Guid>();
        foreach (var approval in approvals)
        {
            approvalOwnerByRecord.TryAdd(approval.CrafterId, approval.AccountProfileId);
        }

        var members = ResolveMembers(hosted).ToArray();
        var memberIds = members.Select(member => member.AccountProfileId).ToHashSet();
        var people = members
            .Concat(approvals
                .Select(approval => approval.AccountProfileId)
                .Distinct()
                .Where(accountId => !memberIds.Contains(accountId))
                .Select(accountId => new WorkforcePerson(accountId, null, null, null, null)))
            .ToArray();
        var personIds = people.Select(person => person.AccountProfileId).ToHashSet();

        var rows = new List<CompanyWorkforceRow>();
        var consumedRecords = new HashSet<Guid>();

        foreach (var person in people)
        {
            var accountId = person.AccountProfileId;
            var personApprovals = approvals.Where(approval => approval.AccountProfileId == accountId).ToArray();
            var main = personApprovals
                .OrderByDescending(approval => commissionsByAssignee.GetValueOrDefault(approval.CrafterId))
                .ThenBy(approval => approval.ApprovedAtUtc)
                .ThenBy(approval => approval.ApprovalId)
                .FirstOrDefault();
            var orderedApprovals = main == null
                ? personApprovals
                : personApprovals.Where(approval => approval != main).Prepend(main).ToArray();

            // Approved records first (main character first); members also keep their bound records.
            var recordIds = orderedApprovals
                .Select(approval => approval.CrafterId)
                .Where(recordId => approvalOwnerByRecord[recordId] == accountId)
                .Concat(person.State == null
                    ? []
                    : bindings
                        .Where(binding => binding.AccountProfileId == accountId &&
                                          (!approvalOwnerByRecord.TryGetValue(binding.LegacyCrafterId, out var owner) || owner == accountId))
                        .Select(binding => binding.LegacyCrafterId))
                .Distinct()
                .ToArray();
            consumedRecords.UnionWith(recordIds);

            var accountName = orderedApprovals
                                  .Select(approval => approval.AccountDisplayName)
                                  .FirstOrDefault(name => !string.IsNullOrWhiteSpace(name))
                              ?? person.DisplayName;
            var characterCount = personApprovals
                .Select(approval => approval.LodestoneCharacterId)
                .Distinct(StringComparer.Ordinal)
                .Count();
            var displayName = main == null
                ? person.DisplayName ?? accountName ?? "Unnamed crafter"
                : FirstText(
                    main.CharacterName,
                    recordsById.GetValueOrDefault(main.CrafterId)?.DisplayName,
                    candidatesById.GetValueOrDefault(main.CrafterId)?.DisplayName,
                    accountName) ?? "Unnamed crafter";

            var invitation = person.State == null
                ? activeInvitations.FirstOrDefault(item => item.LegacyCrafterId is { } id && recordIds.Contains(id))
                : null;
            var (relationship, access) = person.State switch
            {
                null when invitation != null => (CompanyWorkforceRelationship.Invited, CompanyWorkforceAccess.Pending),
                null => (CompanyWorkforceRelationship.Contractor, CompanyWorkforceAccess.None),
                "pending" => (CompanyWorkforceRelationship.Requested, CompanyWorkforceAccess.Pending),
                _ => (person.Role switch
                {
                    "owner" => CompanyWorkforceRelationship.Owner,
                    "operator" => CompanyWorkforceRelationship.Operator,
                    _ => CompanyWorkforceRelationship.Crafter
                }, CompanyWorkforceAccess.Active)
            };

            var assignmentIds = recordIds.Append(accountId).ToHashSet();
            rows.Add(new CompanyWorkforceRow(
                $"account:{accountId:N}",
                displayName,
                FormatPersonSecondary(person, main, recordsById, accountName, characterCount),
                relationship,
                access,
                accountId,
                person.Member,
                person.State == "pending"
                    ? requests.FirstOrDefault(item => item.AccountProfileId == accountId)
                    : null,
                invitation,
                recordIds,
                ActiveOrdersFor(orders, assignmentIds),
                CountCommissions(orders, assignmentIds),
                recordIds.Select(id => recordsById.GetValueOrDefault(id)?.LodestoneAvatarUrl)
                    .FirstOrDefault(url => !string.IsNullOrWhiteSpace(url)))
            {
                Approvals = orderedApprovals,
                AccountDisplayName = accountName
            });
        }

        var residualIds = recordsById.Keys
            .Concat(candidatesById.Keys)
            .Where(id => !consumedRecords.Contains(id))
            .Distinct()
            .ToArray();
        // Orders assigned to an account bound to a residual record (e.g. a former member) stay
        // that record's history unless the account is a person row; each account counts once.
        var residualBindings = bindings
            .Where(binding => !personIds.Contains(binding.AccountProfileId) && !consumedRecords.Contains(binding.LegacyCrafterId))
            .ToArray();
        foreach (var recordId in residualIds)
        {
            recordsById.TryGetValue(recordId, out var record);
            candidatesById.TryGetValue(recordId, out var candidate);
            var invitation = activeInvitations.FirstOrDefault(item => item.LegacyCrafterId == recordId);
            // Without approvals we cannot tell whether an account claims this record; keep it a freelancer.
            var (relationship, access) = invitation != null
                ? (CompanyWorkforceRelationship.Invited, CompanyWorkforceAccess.Pending)
                : approvalsKnown
                    ? (CompanyWorkforceRelationship.NoAccount, CompanyWorkforceAccess.None)
                    : (CompanyWorkforceRelationship.Contractor, CompanyWorkforceAccess.None);
            var assignmentIds = AssignmentIdsForRecord(recordId, residualBindings);
            rows.Add(new CompanyWorkforceRow(
                $"record:{recordId:N}",
                record?.DisplayName ?? candidate?.DisplayName ?? "Unnamed freelancer",
                record != null ? FormatLocation(record.WorldName, record.DataCenter) : FormatLocation(candidate?.WorldName, null),
                relationship,
                access,
                null,
                null,
                null,
                invitation,
                [recordId],
                ActiveOrdersFor(orders, assignmentIds),
                CountCommissions(orders, assignmentIds),
                string.IsNullOrWhiteSpace(record?.LodestoneAvatarUrl) ? null : record.LodestoneAvatarUrl));
        }

        return rows
            .OrderBy(row => row.IsMemberSide ? 0 : row.IsUnlinked ? 2 : 1)
            .ThenBy(row => row.Relationship)
            .ThenBy(row => row.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    /// <summary>
    /// Assignee ids whose orders belong to a crafter record: the record itself plus each bound
    /// account whose canonical record (lowest record id among its bindings) it is, so an account
    /// bound to several records never has its orders counted more than once.
    /// </summary>
    private static IReadOnlySet<Guid> AssignmentIdsForRecord(Guid recordId, IReadOnlyList<CompanyCrafterBinding> bindings)
    {
        var ids = new HashSet<Guid> { recordId };
        foreach (var account in bindings.GroupBy(binding => binding.AccountProfileId))
        {
            if (account.Min(binding => binding.LegacyCrafterId) == recordId)
            {
                ids.Add(account.Key);
            }
        }

        return ids;
    }

    public static string FormatLocation(string? world, string? dataCenter)
    {
        if (string.IsNullOrWhiteSpace(world) && string.IsNullOrWhiteSpace(dataCenter))
        {
            return "No world set";
        }

        if (string.IsNullOrWhiteSpace(world))
        {
            return dataCenter!;
        }

        return string.IsNullOrWhiteSpace(dataCenter) ? world : $"{world} · {dataCenter}";
    }

    public static IReadOnlyList<TradeOrder> ActiveOrdersFor(IReadOnlyList<TradeOrder> orders, IReadOnlySet<Guid> assignmentIds) => orders
        .Where(order => order.AssignedCrafterId is { } id &&
                        assignmentIds.Contains(id) &&
                        !TradeOrderStatusWorkflow.IsArchived(order.Status))
        .OrderByDescending(order => order.CommissionedAtUtc)
        .ToArray();

    private static int CountCommissions(IReadOnlyList<TradeOrder> orders, IReadOnlySet<Guid> assignmentIds) =>
        orders.Count(order => order.AssignedCrafterId is { } id && assignmentIds.Contains(id));

    private static string? FormatPersonSecondary(
        WorkforcePerson person,
        CompanyCharacterApprovalView? main,
        IReadOnlyDictionary<Guid, TradeCrafterProfile> recordsById,
        string? accountName,
        int characterCount)
    {
        var requested = person is { State: "pending", Member: { } requester }
            ? $"Requested {requester.RequestedAtUtc.ToLocalTime():MMM d}"
            : null;
        if (main == null)
        {
            // No approved character: today's member line.
            return person.Member == null
                ? null
                : requested ?? (person.Member.DiscordLinked ? "Discord linked" : "Discord not linked");
        }

        var parts = new List<string?>
        {
            FirstText(main.HomeWorld, recordsById.GetValueOrDefault(main.CrafterId)?.WorldName),
            accountName
        };
        if (characterCount > 1)
        {
            parts.Add(characterCount == 2 ? "+1 character" : $"+{characterCount - 1} characters");
        }

        parts.Add(requested);
        var text = string.Join(" · ", parts.Where(part => !string.IsNullOrWhiteSpace(part)));
        return text.Length == 0 ? null : text;
    }

    private static string? FirstText(params string?[] values) =>
        values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));

    private static IEnumerable<WorkforcePerson> ResolveMembers(CompanyWorkforceHostedFacts hosted)
    {
        if (hosted.Members != null)
        {
            // One row per stable account id; a duplicated projection never yields a second person.
            return hosted.Members
                .Where(member => member.State is "active" or "pending")
                .GroupBy(member => member.AccountProfileId)
                .Select(group => group.OrderBy(member => member.State == "active" ? 0 : 1).First())
                .Select(member => new WorkforcePerson(member.AccountProfileId, member.DisplayName, member.Role, member.State, member));
        }

        return (hosted.HubRoster ?? [])
            .GroupBy(member => member.AccountProfileId)
            .Select(group => group.First())
            .Select(member => new WorkforcePerson(member.AccountProfileId, member.DisplayName, member.Role, "active", null));
    }

    // State is null for an approval-only person (a freelancer with no membership).
    private sealed record WorkforcePerson(Guid AccountProfileId, string? DisplayName, string? Role, string? State, CompanyMember? Member);
}
