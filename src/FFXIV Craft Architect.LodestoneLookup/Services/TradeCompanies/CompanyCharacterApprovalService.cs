using FFXIV_Craft_Architect.Core.Models;

namespace FFXIV_Craft_Architect.LodestoneLookup.Services.TradeCompanies;

/// <summary>
/// Turns a commissioner's identity confirmation into a standing character approval.
/// Approvals, not crafter bindings, decide whether a later claim by the same account
/// for the same character skips identity review.
/// </summary>
public sealed class CompanyCharacterApprovalService(
    SqliteMembershipStore memberships,
    ILogger<CompanyCharacterApprovalService> logger)
{
    public const string ApprovedForAnotherAccountCode = "character_approved_for_another_account";

    public const string ApprovedForAnotherAccountMessage =
        "This character is already approved for a different Discord account in this company, " +
        "so this claim cannot be confirmed. Reject the claim instead.";

    /// <summary>
    /// The other account's active approval that forbids confirming this claim's account
    /// as the character, or null when the confirmation may proceed. Claims without
    /// account evidence never create approvals, so they are not checked.
    /// </summary>
    public async Task<CompanyCharacterApproval?> FindConfirmationConflictAsync(
        CompanyId companyId,
        CompanyCommissionClaim? claim,
        string? lodestoneCharacterId,
        CancellationToken cancellationToken = default)
    {
        if (claim?.AccountEvidence is not { ProfileId: var accountProfileId } ||
            accountProfileId == Guid.Empty)
        {
            return null;
        }

        var approval = await memberships.LoadActiveCharacterApprovalAsync(
            companyId,
            lodestoneCharacterId,
            cancellationToken);
        return approval != null && approval.AccountProfileId != accountProfileId
            ? approval
            : null;
    }

    /// <summary>
    /// Records the approval a committed identity confirmation implies. The commission
    /// has already committed, so a failure here is logged rather than thrown; its only
    /// consequence is that this account's next claim for the character is reviewed again.
    /// </summary>
    public async Task RecordConfirmedClaimAsync(
        TradeCompanyCommission commission,
        CancellationToken cancellationToken = default)
    {
        var claim = commission.ActiveClaim;
        if (claim?.AccountEvidence is not { } evidence || evidence.ProfileId == Guid.Empty)
        {
            return;
        }

        var identity = commission.Gates.Identity;
        var lodestone = SqliteMembershipStore.NormalizeApprovalLodestoneId(identity.LodestoneCharacterId);
        if (identity.State != CompanyCommissionClearanceState.Satisfied ||
            lodestone == null ||
            claim.CrafterId is not { } crafterId ||
            crafterId == Guid.Empty ||
            string.IsNullOrWhiteSpace(identity.ConfirmedByActorId))
        {
            logger.LogWarning(
                "Confirmed claim {ClaimId} on commission {CommissionId} in company {CompanyId} for account {AccountProfileId} was not recorded as a character approval: identity {IdentityState}, Lodestone {LodestoneCharacterId}, crafter {CrafterId}, confirmed by {ConfirmedBy}.",
                claim.ClaimId,
                commission.CommissionId,
                commission.CompanyId,
                evidence.ProfileId,
                identity.State,
                lodestone ?? "none",
                claim.CrafterId?.ToString("D") ?? "none",
                identity.ConfirmedByActorId ?? "none");
            return;
        }

        try
        {
            var result = await memberships.RecordCharacterApprovalAsync(
                commission.CompanyId,
                evidence.ProfileId,
                lodestone,
                crafterId,
                identity.ConfirmedByActorId,
                CharacterApprovalSource.CommissionerConfirmation,
                cancellationToken);
            if (result.Status == CharacterApprovalMutationStatus.Conflict)
            {
                logger.LogWarning(
                    "Confirmed claim {ClaimId} on commission {CommissionId} in company {CompanyId}: Lodestone {LodestoneCharacterId} is approved for account {ApprovedAccountProfileId}, so account {AccountProfileId} (crafter {CrafterId}) was not approved.",
                    claim.ClaimId,
                    commission.CommissionId,
                    commission.CompanyId,
                    lodestone,
                    result.Approval?.AccountProfileId,
                    evidence.ProfileId,
                    crafterId);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(
                "Recording the character approval for company {CompanyId}, commission {CommissionId}, account {AccountProfileId}, crafter {CrafterId} timed out after the commission committed; the next claim will be reviewed again.",
                commission.CompanyId,
                commission.CommissionId,
                evidence.ProfileId,
                crafterId);
        }
        catch (Exception exception)
        {
            logger.LogWarning(
                exception,
                "Recording the character approval for company {CompanyId}, commission {CommissionId}, account {AccountProfileId}, crafter {CrafterId} failed after the commission committed; the next claim will be reviewed again.",
                commission.CompanyId,
                commission.CommissionId,
                evidence.ProfileId,
                crafterId);
        }
    }
}
