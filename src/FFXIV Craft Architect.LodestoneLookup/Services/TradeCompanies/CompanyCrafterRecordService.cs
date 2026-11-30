using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FFXIV_Craft_Architect.Core.Models;
using FFXIV_Craft_Architect.LodestoneLookup.Services.ProfileHosting;

namespace FFXIV_Craft_Architect.LodestoneLookup.Services.TradeCompanies;

public enum CompanyCrafterRecordStatus
{
    Found,
    Created,
    // The company has no single hosting profile, so no trusted roster to write to.
    NoTrustedHost,
    // The claim carries no exact Lodestone character to resolve.
    NoCharacter,
    // The host refused the write (for example a retired company).
    WriteRefused
}

public sealed record CompanyCrafterRecordResult(
    CompanyCrafterRecordStatus Status,
    Guid? CrafterId,
    string? ErrorCode = null,
    string? ErrorMessage = null,
    // The hosting profile revision the create committed at; only set when Created.
    long? CreatedAtServerRevision = null)
{
    public bool Success => CrafterId.HasValue;
}

/// <summary>
/// The host owns the company crafter record a confirmed claim points at: one record per
/// company per exact Lodestone character. Confirmation reuses that record or creates it
/// from the claim's verified character on the company's hosting profile, so browsers no
/// longer create, pick or overwrite crafters to confirm a claim.
/// </summary>
public sealed class CompanyCrafterRecordService(
    SqliteProfileHostStore profiles,
    SqliteMembershipStore memberships,
    ILogger<CompanyCrafterRecordService> logger)
{
    private const int MaximumCreateAttempts = 3;

    private readonly CompanyHostProfileResolver hosts = new(profiles);

    /// <summary>
    /// The ID a company's record for one Lodestone character is created under. Two
    /// concurrent creates for the same character collide on it, so the loser reuses the
    /// winner's record instead of adding a second one.
    /// </summary>
    public static Guid CrafterIdFor(CompanyId companyId, string lodestoneCharacterId)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(
            $"company-crafter:{companyId.Value:D}:{lodestoneCharacterId.Trim()}"));
        var bytes = hash.AsSpan(0, 16).ToArray();
        // RFC 9562 name-based layout: version 5, variant 10.
        bytes[6] = (byte)((bytes[6] & 0x0F) | 0x50);
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);
        return new Guid(bytes, bigEndian: true);
    }

    public async Task<CompanyCrafterRecordResult> ResolveOrCreateAsync(
        CompanyId companyId,
        CompanyCommissionClaimantCharacter? character,
        CancellationToken cancellationToken = default)
    {
        var lodestone = SqliteMembershipStore.NormalizeApprovalLodestoneId(character?.LodestoneCharacterId);
        if (character == null || lodestone == null)
        {
            return new CompanyCrafterRecordResult(
                CompanyCrafterRecordStatus.NoCharacter,
                null,
                "claimant_character_required",
                "The claim has no verified Lodestone character to confirm.");
        }

        var host = await hosts.ResolveAsync(companyId, cancellationToken);
        if (host is not { Status: CompanyHostProfileStatus.Resolved, ProfileId: { } hostProfileId })
        {
            logger.LogWarning(
                "Crafter record for company {CompanyId} character {Lodestone} not resolved: host profile is {HostStatus} ({CandidateCount} candidates).",
                companyId,
                lodestone,
                host.Status,
                host.CandidateProfileIds.Count);
            return new CompanyCrafterRecordResult(
                CompanyCrafterRecordStatus.NoTrustedHost,
                null,
                "company_host_unresolved",
                host.Status == CompanyHostProfileStatus.Ambiguous
                    ? "The company is held by more than one profile, so its crafter roster cannot be written."
                    : "The company has no hosting profile, so its crafter roster cannot be written.");
        }

        var preferredId = CrafterIdFor(companyId, lodestone);
        for (var attempt = 0; attempt < MaximumCreateAttempts; attempt++)
        {
            var existing = await FindAsync(
                hostProfileId,
                companyId,
                lodestone,
                character.ClaimantCharacterId,
                cancellationToken);
            if (existing != null)
            {
                return new CompanyCrafterRecordResult(CompanyCrafterRecordStatus.Found, existing);
            }

            // A tombstone or a foreign row can sit at the preferred ID; a random ID still
            // yields exactly one live record, and later lookups find it by Lodestone ID.
            var crafterId = attempt == 0 ? preferredId : Guid.NewGuid();
            var now = DateTime.UtcNow;
            var crafter = new TradeCrafterProfile
            {
                Id = crafterId,
                CompanyProfileId = companyId.Value,
                DisplayName = character.CharacterName.Trim(),
                WorldName = character.HomeWorld.Trim(),
                LodestoneCharacterId = lodestone,
                LodestoneProfileUrl = character.LodestoneProfileUrl?.Trim(),
                LodestoneLastSyncedAtUtc = now,
                SyncState = TradeSyncState.Synced,
                CreatedAtUtc = now,
                UpdatedAtUtc = now
            };
            var put = await profiles.PutObjectAsync(
                hostProfileId,
                ProfileSyncCollections.TradeCrafters,
                crafterId.ToString("D"),
                JsonSerializer.Serialize(crafter, ProfileSyncJson.CreateOptions()),
                expectedRevision: 0,
                cancellationToken);
            if (put.Success)
            {
                logger.LogInformation(
                    "Created crafter record {CrafterId} for company {CompanyId} character {Lodestone} on host {HostProfileId}.",
                    crafterId,
                    companyId,
                    lodestone,
                    hostProfileId);
                return new CompanyCrafterRecordResult(
                    CompanyCrafterRecordStatus.Created,
                    crafterId,
                    CreatedAtServerRevision: put.ServerRevision);
            }
            if (!put.Conflict || put.ErrorCode == "retired_object")
            {
                logger.LogWarning(
                    "Crafter record {CrafterId} for company {CompanyId} character {Lodestone} was refused by the host: {ErrorCode} {ErrorMessage}",
                    crafterId,
                    companyId,
                    lodestone,
                    put.ErrorCode,
                    put.ErrorMessage);
                return new CompanyCrafterRecordResult(
                    CompanyCrafterRecordStatus.WriteRefused,
                    null,
                    put.ErrorCode ?? "crafter_record_refused",
                    put.ErrorMessage ?? "The company crafter record could not be written.");
            }
            // Conflict: another writer got there first; look again.
        }

        logger.LogWarning(
            "Crafter record for company {CompanyId} character {Lodestone} not created after {Attempts} conflicting attempts.",
            companyId,
            lodestone,
            MaximumCreateAttempts);
        return new CompanyCrafterRecordResult(
            CompanyCrafterRecordStatus.WriteRefused,
            null,
            "crafter_record_conflict",
            "The company crafter record kept changing while it was being created. Try again.");
    }

    // The one live record for this character. Legacy duplicates still exist until
    // consolidation merges them; the approved record wins, then the record the claim
    // already names, then the oldest.
    private async Task<Guid?> FindAsync(
        string hostProfileId,
        CompanyId companyId,
        string lodestone,
        Guid claimantCharacterId,
        CancellationToken cancellationToken)
    {
        var matches = (await hosts.LoadCraftersAsync(hostProfileId, companyId, cancellationToken))
            .Where(row => string.Equals(
                SqliteMembershipStore.NormalizeApprovalLodestoneId(row.Crafter.LodestoneCharacterId),
                lodestone,
                StringComparison.Ordinal))
            .Select(row => row.Crafter)
            .ToArray();
        if (matches.Length == 0)
        {
            return null;
        }

        var approval = await memberships.LoadActiveCharacterApprovalAsync(
            companyId,
            lodestone,
            cancellationToken);
        return matches.FirstOrDefault(crafter => crafter.Id == approval?.CrafterId)?.Id
            ?? matches.FirstOrDefault(crafter => crafter.Id == claimantCharacterId)?.Id
            ?? matches
                .OrderBy(crafter => crafter.CreatedAtUtc)
                .ThenBy(crafter => crafter.Id)
                .First().Id;
    }
}
