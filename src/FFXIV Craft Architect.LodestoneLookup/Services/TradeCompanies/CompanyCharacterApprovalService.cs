using FFXIV_Craft_Architect.Core.Models;
using FFXIV_Craft_Architect.LodestoneLookup.Services.ProfileHosting;

namespace FFXIV_Craft_Architect.LodestoneLookup.Services.TradeCompanies;

/// <summary>
/// The 409 a commissioner sees when the confirmed character already stands approved for
/// another account: which approval blocks it, whose it is, and since when.
/// </summary>
public sealed record CharacterApprovalConflictResponse(
    string Error,
    string Message,
    Guid ApprovalId,
    string? ApprovedAccountDisplayName,
    DateTimeOffset ApprovedAtUtc);

/// <summary>
/// Turns a commissioner's identity confirmation into a standing character approval.
/// Approvals, not crafter bindings, decide whether a later claim by the same account
/// for the same character skips identity review.
/// </summary>
public sealed class CompanyCharacterApprovalService(
    SqliteMembershipStore memberships,
    SqliteProfileHostStore profiles,
    ILogger<CompanyCharacterApprovalService> logger)
{
    public const string ApprovedForAnotherAccountCode = "character_approved_for_another_account";

    public const string ApprovedForAnotherAccountMessage =
        "This character is already approved for a different Discord account in this company. " +
        "Revoking that approval allows this confirmation.";

    private static readonly string[] ProfileActorPrefixes = ["company-grant:", "account-profile:"];

    /// <summary>
    /// Records, before the confirmation commits, the approval that confirming this
    /// claim implies. The active-character unique index decides between concurrent
    /// confirmations: a Conflict result means another account holds the character and
    /// the confirmation must not commit; Applied means this call created the approval
    /// and the caller must release it if the commit does not happen; Replayed means the
    /// account already held it. Null means the confirmation implies no approval (no
    /// account evidence, or a confirmation the workflow will refuse anyway).
    /// </summary>
    public async Task<CharacterApprovalMutationResult?> ReserveConfirmationAsync(
        TradeCompanyCommission? commission,
        ConfirmCompanyCommissionIdentityCommand confirm,
        string approvedByActorId,
        CancellationToken cancellationToken = default)
    {
        if (commission?.ActiveClaim?.AccountEvidence is not { ProfileId: var accountProfileId } ||
            accountProfileId == Guid.Empty ||
            confirm.CrafterId == Guid.Empty ||
            SqliteMembershipStore.NormalizeApprovalLodestoneId(confirm.LodestoneCharacterId) is not { } lodestone ||
            !string.Equals(
                commission.ClaimantCharacter?.LodestoneCharacterId,
                confirm.LodestoneCharacterId,
                StringComparison.Ordinal))
        {
            return null;
        }

        return await memberships.RecordCharacterApprovalAsync(
            commission.CompanyId,
            accountProfileId,
            lodestone,
            confirm.CrafterId,
            approvedByActorId,
            CharacterApprovalSource.CommissionerConfirmation,
            cancellationToken);
    }

    /// <summary>
    /// Whether the stored commission carries the confirmation the approval was reserved for.
    /// </summary>
    public static bool IsConfirmedBy(TradeCompanyCommission? commission, CompanyCharacterApproval approval) =>
        commission?.Gates.Identity is { State: CompanyCommissionClearanceState.Satisfied } identity &&
        string.Equals(
            SqliteMembershipStore.NormalizeApprovalLodestoneId(identity.LodestoneCharacterId),
            approval.LodestoneCharacterId,
            StringComparison.Ordinal) &&
        commission.ActiveClaim?.AccountEvidence?.ProfileId == approval.AccountProfileId;

    /// <summary>
    /// Undoes an approval this request reserved when its confirmation did not commit.
    /// It never throws: a release that fails leaves a standing approval no commission
    /// backs, so it is logged with everything needed to remove it by hand.
    /// </summary>
    public async Task ReleaseReservationAsync(
        CompanyCharacterApproval reservation,
        Guid commissionId,
        string why)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            if (await memberships.DeleteReservedCharacterApprovalAsync(
                    reservation.CompanyId,
                    reservation.ApprovalId,
                    timeout.Token))
            {
                logger.LogInformation(
                    "Released character approval {ApprovalId} reserved for account {AccountProfileId} as Lodestone {LodestoneCharacterId} in company {CompanyId}: the confirmation on commission {CommissionId} did not commit ({Reason}).",
                    reservation.ApprovalId,
                    reservation.AccountProfileId,
                    reservation.LodestoneCharacterId,
                    reservation.CompanyId,
                    commissionId,
                    why);
                return;
            }
            logger.LogWarning(
                "Could not release character approval {ApprovalId} for account {AccountProfileId} as Lodestone {LodestoneCharacterId} in company {CompanyId} after the confirmation on commission {CommissionId} did not commit ({Reason}): the reserved row was no longer an unrevoked commissioner confirmation.",
                reservation.ApprovalId,
                reservation.AccountProfileId,
                reservation.LodestoneCharacterId,
                reservation.CompanyId,
                commissionId,
                why);
        }
        catch (Exception exception)
        {
            logger.LogWarning(
                exception,
                "Releasing character approval {ApprovalId} for account {AccountProfileId} as Lodestone {LodestoneCharacterId} in company {CompanyId} failed after the confirmation on commission {CommissionId} did not commit ({Reason}); the approval still stands and must be revoked or removed.",
                reservation.ApprovalId,
                reservation.AccountProfileId,
                reservation.LodestoneCharacterId,
                reservation.CompanyId,
                commissionId,
                why);
        }
    }

    public async Task<CharacterApprovalConflictResponse> DescribeConflictAsync(
        CompanyCharacterApproval conflicting,
        CancellationToken cancellationToken = default) =>
        new(
            ApprovedForAnotherAccountCode,
            ApprovedForAnotherAccountMessage,
            conflicting.ApprovalId,
            await ResolveAccountDisplayNameAsync(conflicting.AccountProfileId, cancellationToken),
            conflicting.ApprovedAtUtc);

    /// <summary>
    /// The account's profile display name, as the membership list shows it.
    /// </summary>
    public async Task<string?> ResolveAccountDisplayNameAsync(
        Guid accountProfileId,
        CancellationToken cancellationToken = default)
    {
        if (accountProfileId == Guid.Empty)
        {
            return null;
        }
        var profile = await profiles.LoadProfileAsync(accountProfileId.ToString("D"), cancellationToken);
        return string.IsNullOrWhiteSpace(profile?.DisplayName) ? null : profile.DisplayName.Trim();
    }

    /// <summary>
    /// The display name behind an actor id that names an account profile, or null for
    /// actors that do not (system and migration actors).
    /// </summary>
    public async Task<string?> ResolveActorDisplayNameAsync(
        string? actorId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(actorId))
        {
            return null;
        }
        foreach (var prefix in ProfileActorPrefixes)
        {
            if (actorId.StartsWith(prefix, StringComparison.Ordinal) &&
                Guid.TryParse(actorId[prefix.Length..], out var profileId))
            {
                return await ResolveAccountDisplayNameAsync(profileId, cancellationToken);
            }
        }
        return null;
    }
}
