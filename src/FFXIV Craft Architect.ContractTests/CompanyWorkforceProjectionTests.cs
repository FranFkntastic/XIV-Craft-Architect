using FFXIV_Craft_Architect.Core.Models;
using FFXIV_Craft_Architect.Web.Services.TradeCompany;

namespace FFXIV_Craft_Architect.ContractTests;

public sealed class CompanyWorkforceProjectionTests
{
    /// <summary>
    /// The workforce table shows exactly one row per person: a freelancer's approved characters
    /// fold into one row with their history and current work summed, a member's approved
    /// character folds into the member's row, and a roster crafter no account claims stays its
    /// own "No account" row that counts only under Everyone.
    /// </summary>
    [Fact]
    public void ApprovedCharactersGroupIntoOneRowPerPerson()
    {
        var companyId = Guid.NewGuid();
        var freelancerId = Guid.NewGuid();
        var memberId = Guid.NewGuid();
        var freelancerMain = Crafter(companyId, "Roster Name A", "Behemoth");
        var freelancerAlt = Crafter(companyId, "Roster Name B", "Excalibur");
        var memberCharacter = Crafter(companyId, "Roster Name C", "Leviathan");
        var unclaimed = Crafter(companyId, "Old Roster Crafter", "Ultros");

        var approvals = new[]
        {
            Approval(freelancerId, "freelancer.account", "1001", freelancerMain.Id, "Alpha Character", "Behemoth", new DateTimeOffset(2026, 11, 21, 0, 0, 0, TimeSpan.Zero)),
            Approval(freelancerId, "freelancer.account", "1002", freelancerAlt.Id, "Beta Character", "Excalibur", new DateTimeOffset(2026, 11, 28, 0, 0, 0, TimeSpan.Zero)),
            Approval(memberId, "member.account", "2001", memberCharacter.Id, "Gamma Character", "Leviathan", new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero))
        };

        var orders = new List<TradeOrder>();
        // Freelancer: 3 done + 1 in progress on the first character, 5 done on the second,
        // and 1 in progress assigned to the account itself.
        orders.AddRange(Orders(companyId, freelancerMain.Id, TradeOrderStatus.Completed, 3));
        orders.AddRange(Orders(companyId, freelancerMain.Id, TradeOrderStatus.InProgress, 1));
        orders.AddRange(Orders(companyId, freelancerAlt.Id, TradeOrderStatus.Completed, 5));
        orders.AddRange(Orders(companyId, freelancerId, TradeOrderStatus.Assigned, 1));
        // Member: 1 done + 1 in progress on the character, 1 done on the account.
        orders.AddRange(Orders(companyId, memberCharacter.Id, TradeOrderStatus.Completed, 1));
        orders.AddRange(Orders(companyId, memberCharacter.Id, TradeOrderStatus.InProgress, 1));
        orders.AddRange(Orders(companyId, memberId, TradeOrderStatus.Completed, 1));
        orders.AddRange(Orders(companyId, unclaimed.Id, TradeOrderStatus.Completed, 1));

        var member = new CompanyMember(memberId, "member.account", "operator", "active", DateTimeOffset.UtcNow.AddDays(-30), DateTimeOffset.UtcNow.AddDays(-29), true, false);

        var rows = CompanyWorkforceProjection.Build(
            [freelancerMain, freelancerAlt, memberCharacter, unclaimed],
            orders,
            new CompanyWorkforceHostedFacts(Members: [member], Approvals: approvals));

        Assert.Equal(3, rows.Count);

        var freelancer = Assert.Single(rows, row => row.AccountProfileId == freelancerId);
        Assert.Equal(CompanyWorkforceRelationship.Contractor, freelancer.Relationship);
        Assert.Equal(CompanyWorkforceAccess.None, freelancer.Access);
        // Main character = most commissions (the second character, 5 vs 4).
        Assert.Equal("Beta Character", freelancer.DisplayName);
        Assert.Equal("Excalibur · freelancer.account · +1 character", freelancer.Secondary);
        Assert.Equal([freelancerAlt.Id, freelancerMain.Id], freelancer.RecordIds);
        Assert.Equal(10, freelancer.CommissionCount);
        Assert.Equal(2, freelancer.ActiveOrders.Count);

        var memberRow = Assert.Single(rows, row => row.AccountProfileId == memberId);
        Assert.Equal(CompanyWorkforceRelationship.Operator, memberRow.Relationship);
        Assert.Equal("Gamma Character", memberRow.DisplayName);
        Assert.Equal([memberCharacter.Id], memberRow.RecordIds);
        Assert.Equal(3, memberRow.CommissionCount);
        Assert.Single(memberRow.ActiveOrders);

        var history = Assert.Single(rows, row => row.RecordIds.Contains(unclaimed.Id));
        Assert.Null(history.AccountProfileId);
        Assert.Equal(CompanyWorkforceRelationship.NoAccount, history.Relationship);
        Assert.Equal(1, history.CommissionCount);
        Assert.Empty(history.ActiveOrders);

        Assert.Equal(3, rows.Count(row => row.Matches(CompanyWorkforceFilter.Everyone)));
        Assert.Equal(memberRow, Assert.Single(rows, row => row.Matches(CompanyWorkforceFilter.Members)));
        Assert.Equal(freelancer, Assert.Single(rows, row => row.Matches(CompanyWorkforceFilter.Contractors)));
    }

    private static TradeCrafterProfile Crafter(Guid companyId, string name, string world) => new()
    {
        Id = Guid.NewGuid(),
        CompanyProfileId = companyId,
        DisplayName = name,
        WorldName = world
    };

    private static CompanyCharacterApprovalView Approval(
        Guid accountId,
        string accountName,
        string lodestoneId,
        Guid crafterId,
        string characterName,
        string world,
        DateTimeOffset approvedAt) =>
        new(Guid.NewGuid(), accountId, accountName, lodestoneId, crafterId, characterName, world, approvedAt, "Commissioner", "commissioner_confirmation", null);

    private static IEnumerable<TradeOrder> Orders(Guid companyId, Guid assigneeId, TradeOrderStatus status, int count) =>
        Enumerable.Range(0, count).Select(index => new TradeOrder
        {
            Id = Guid.NewGuid(),
            CompanyProfileId = companyId,
            Title = $"Order {index}",
            Status = status,
            AssignedCrafterId = assigneeId
        });
}
