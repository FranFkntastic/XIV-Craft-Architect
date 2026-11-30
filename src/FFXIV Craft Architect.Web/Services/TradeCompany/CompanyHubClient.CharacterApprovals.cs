using System.Net;
using System.Net.Http.Json;

namespace FFXIV_Craft_Architect.Web.Services.TradeCompany;

public sealed partial class CompanyHubClient
{
    // Owner/Operator only. Active approvals unless includeRevoked is set.
    public async Task<IReadOnlyList<CompanyCharacterApprovalView>> LoadCharacterApprovalsAsync(
        string companyId,
        bool includeRevoked = false,
        CancellationToken cancellationToken = default) =>
        await GetListAsync<CompanyCharacterApprovalView>(
            $"trade/v1/companies/{Uri.EscapeDataString(companyId)}/character-approvals" +
            (includeRevoked ? "?includeRevoked=true" : string.Empty),
            cancellationToken);

    public async Task<CharacterApprovalRevokeOutcome> RevokeCharacterApprovalAsync(
        string companyId,
        Guid approvalId,
        CancellationToken cancellationToken = default)
    {
        using var response = await SendAsync(
            HttpMethod.Post,
            $"trade/v1/companies/{Uri.EscapeDataString(companyId)}/character-approvals/{approvalId:D}/revoke",
            null,
            cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return CharacterApprovalRevokeOutcome.NotFound;
        }

        await EnsureHubSuccessAsync(response, cancellationToken);
        var result = await response.Content.ReadFromJsonAsync<CharacterApprovalRevocation>(JsonOptions, cancellationToken);
        return result?.Outcome == "already_revoked"
            ? CharacterApprovalRevokeOutcome.AlreadyRevoked
            : CharacterApprovalRevokeOutcome.Revoked;
    }
}

/// <summary>A company's permanent approval of one account + Lodestone character.</summary>
public sealed record CompanyCharacterApprovalView(
    Guid ApprovalId,
    Guid AccountProfileId,
    string? AccountDisplayName,
    string LodestoneCharacterId,
    Guid CrafterId,
    string? CharacterName,
    string? HomeWorld,
    DateTimeOffset ApprovedAtUtc,
    string? ApprovedByDisplayName,
    string Source,
    DateTimeOffset? RevokedAtUtc)
{
    public bool IsActive => RevokedAtUtc == null;
}

public enum CharacterApprovalRevokeOutcome
{
    Revoked,
    AlreadyRevoked,
    NotFound
}

file sealed record CharacterApprovalRevocation(string? Outcome, CompanyCharacterApprovalView? Approval);
