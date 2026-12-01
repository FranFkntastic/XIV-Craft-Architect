using FFXIV_Craft_Architect.Core.Models;
using FFXIV_Craft_Architect.LodestoneLookup.Services.ProfileHosting;

namespace FFXIV_Craft_Architect.LodestoneLookup.Services.TradeCompanies;

public sealed record CompanyCrafterCandidate(
    Guid CrafterId,
    string DisplayName,
    string? WorldName,
    string? LodestoneCharacterId);

public sealed record HostedCompanyCrafter(
    string HostProfileId,
    TradeCrafterProfile Crafter,
    long Revision,
    string PayloadJson);

/// <summary>
/// Read access to a company's crafter records, as held by the company's single hosting
/// profile. Says nothing about which account a record belongs to; character approvals
/// decide that.
/// </summary>
public sealed class CompanyCrafterDirectory(SqliteProfileHostStore profiles)
{
    private readonly CompanyHostProfileResolver hosts = new(profiles);

    /// <summary>
    /// Every live company crafter row from the company's hosting profile, with the sync
    /// revision needed to update or tombstone it.
    /// </summary>
    public async Task<IReadOnlyList<HostedCompanyCrafter>> LoadCompanyCraftersAsync(
        CompanyId companyId,
        CancellationToken cancellationToken = default) =>
        await hosts.ResolveAsync(companyId, cancellationToken) is
        { Status: CompanyHostProfileStatus.Resolved, ProfileId: { } hostProfileId }
            ? await hosts.LoadCraftersAsync(hostProfileId, companyId, cancellationToken)
            : [];

    public async Task<IReadOnlyList<CompanyCrafterCandidate>> LoadCandidatesAsync(
        CompanyId companyId,
        CancellationToken cancellationToken = default) =>
        (await LoadCompanyCraftersAsync(companyId, cancellationToken))
            .Select(item => new CompanyCrafterCandidate(
                item.Crafter.Id,
                string.IsNullOrWhiteSpace(item.Crafter.DisplayName)
                    ? "Unnamed freelancer"
                    : item.Crafter.DisplayName.Trim(),
                string.IsNullOrWhiteSpace(item.Crafter.WorldName)
                    ? null
                    : item.Crafter.WorldName.Trim(),
                NormalizeLodestoneId(item.Crafter.LodestoneCharacterId)))
            .OrderBy(item => item.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(item => item.CrafterId)
            .ToArray();

    public async Task<bool> IsCompanyCrafterAsync(
        CompanyId companyId,
        Guid crafterId,
        CancellationToken cancellationToken = default) =>
        (await LoadCompanyCraftersAsync(companyId, cancellationToken))
        .Any(item => item.Crafter.Id == crafterId);

    public static string? NormalizeLodestoneId(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

/// <summary>
/// Who a commission claim belongs to. Claims made by a signed-in account carry that
/// account as committed evidence, which is authoritative. Older member claims carry no
/// evidence and name the member's account directly as the crafter or claimant character.
/// Bearer-link participants are authorized by their credential, not by this check.
/// </summary>
public static class ClaimOwnership
{
    public static bool IsOwnedBy(CompanyCommissionClaim? claim, Guid accountProfileId) =>
        claim != null &&
        accountProfileId != Guid.Empty &&
        (claim.AccountEvidence is { } evidence
            ? evidence.ProfileId == accountProfileId
            : claim.CrafterId == accountProfileId ||
              claim.ClaimantCharacterId == accountProfileId);
}
