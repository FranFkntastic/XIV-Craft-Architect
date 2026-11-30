using System.Data;
using System.Globalization;
using FFXIV_Craft_Architect.Core.Models;
using Microsoft.Data.Sqlite;

namespace FFXIV_Craft_Architect.LodestoneLookup.Services.TradeCompanies;

public enum CharacterApprovalSource
{
    // A commissioner confirmed the claimant's account and character on a live claim.
    CommissionerConfirmation,
    // Reconstructed once from history that shows a commissioner approved the pair.
    Backfill
}

/// <summary>
/// A commissioner's standing approval that one account is one exact Lodestone
/// character in one company. It is independent of crafter account bindings and only
/// an explicit revocation ends it. CrafterId points at the crafter record the
/// approval was made for; it follows crafter merges and is repaired when the record
/// is gone, but it never decides who is approved.
/// </summary>
public sealed record CompanyCharacterApproval(
    Guid ApprovalId,
    CompanyId CompanyId,
    Guid AccountProfileId,
    string LodestoneCharacterId,
    Guid CrafterId,
    string ApprovedByActorId,
    DateTimeOffset ApprovedAtUtc,
    CharacterApprovalSource Source,
    DateTimeOffset? RevokedAtUtc,
    string? RevokedByActorId);

public enum CharacterApprovalMutationStatus
{
    Applied,
    Replayed,
    // The character already has an active approval for a different account; the
    // result carries that approval.
    Conflict,
    NotFound
}

public sealed record CharacterApprovalMutationResult(
    CharacterApprovalMutationStatus Status,
    CompanyCharacterApproval? Approval = null);

// Character approvals: one company, one account, one exact Lodestone character.
public sealed partial class SqliteMembershipStore
{
    private const int SqliteConstraintError = 19;

    private const string ApprovalColumns = """
        approval_id, company_id, account_profile_id, lodestone_character_id, crafter_id,
        approved_by_actor_id, approved_at_utc, source, revoked_at_utc, revoked_by_actor_id
        """;

    public async Task<CompanyCharacterApproval?> LoadActiveCharacterApprovalAsync(
        CompanyId companyId,
        Guid accountProfileId,
        string? lodestoneCharacterId,
        CancellationToken cancellationToken = default)
    {
        var approval = await LoadActiveCharacterApprovalAsync(
            companyId,
            lodestoneCharacterId,
            cancellationToken);
        return approval != null && accountProfileId != Guid.Empty &&
            approval.AccountProfileId == accountProfileId
                ? approval
                : null;
    }

    public async Task<CompanyCharacterApproval?> LoadActiveCharacterApprovalAsync(
        CompanyId companyId,
        string? lodestoneCharacterId,
        CancellationToken cancellationToken = default)
    {
        var lodestone = NormalizeApprovalLodestoneId(lodestoneCharacterId);
        if (companyId.Value == Guid.Empty || lodestone == null)
        {
            return null;
        }

        await using var connection = await OpenAsync(cancellationToken);
        await EnsureSchemaAsync(connection, cancellationToken);
        return await LoadActiveCharacterApprovalAsync(
            connection,
            null,
            companyId,
            lodestone,
            cancellationToken);
    }

    public async Task<IReadOnlyList<CompanyCharacterApproval>> LoadActiveCharacterApprovalsAsync(
        CompanyId companyId,
        CancellationToken cancellationToken = default)
    {
        if (companyId.Value == Guid.Empty)
        {
            return [];
        }

        await using var connection = await OpenAsync(cancellationToken);
        await EnsureSchemaAsync(connection, cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT {ApprovalColumns}
            FROM company_character_approvals
            WHERE company_id = $companyId AND revoked_at_utc IS NULL
            ORDER BY approved_at_utc, approval_id;
            """;
        command.Parameters.AddWithValue("$companyId", companyId.ToString());
        var approvals = new List<CompanyCharacterApproval>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            approvals.Add(ReadCharacterApproval(reader));
        }
        return approvals;
    }

    /// <summary>
    /// The account's own active approvals, across companies, oldest first.
    /// </summary>
    public async Task<IReadOnlyList<CompanyCharacterApproval>> LoadActiveCharacterApprovalsForAccountAsync(
        Guid accountProfileId,
        CancellationToken cancellationToken = default)
    {
        if (accountProfileId == Guid.Empty)
        {
            return [];
        }

        await using var connection = await OpenAsync(cancellationToken);
        await EnsureSchemaAsync(connection, cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT {ApprovalColumns}
            FROM company_character_approvals
            WHERE account_profile_id = $accountProfileId AND revoked_at_utc IS NULL
            ORDER BY approved_at_utc, approval_id;
            """;
        command.Parameters.AddWithValue("$accountProfileId", accountProfileId.ToString("D"));
        var approvals = new List<CompanyCharacterApproval>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            approvals.Add(ReadCharacterApproval(reader));
        }
        return approvals;
    }

    /// <summary>
    /// Records that the account is the character in this company. Recording an
    /// approval that already stands for the same account is a replay that changes
    /// nothing; a character approved for another account is refused as a conflict and
    /// nothing is written.
    /// </summary>
    public async Task<CharacterApprovalMutationResult> RecordCharacterApprovalAsync(
        CompanyId companyId,
        Guid accountProfileId,
        string lodestoneCharacterId,
        Guid crafterId,
        string approvedByActorId,
        CharacterApprovalSource source,
        CancellationToken cancellationToken = default)
    {
        RequireIdentity(companyId, accountProfileId);
        var lodestone = NormalizeApprovalLodestoneId(lodestoneCharacterId) ??
            throw new ArgumentException("A Lodestone character ID is required.", nameof(lodestoneCharacterId));
        if (crafterId == Guid.Empty)
        {
            throw new ArgumentException("A crafter ID is required.", nameof(crafterId));
        }
        if (string.IsNullOrWhiteSpace(approvedByActorId))
        {
            throw new ArgumentException("The approving actor is required.", nameof(approvedByActorId));
        }

        await using var connection = await OpenAsync(cancellationToken);
        await EnsureSchemaAsync(connection, cancellationToken);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(
            IsolationLevel.Serializable,
            cancellationToken);
        var existing = await LoadActiveCharacterApprovalAsync(
            connection,
            transaction,
            companyId,
            lodestone,
            cancellationToken);
        if (existing != null)
        {
            await transaction.CommitAsync(cancellationToken);
            return new CharacterApprovalMutationResult(
                existing.AccountProfileId == accountProfileId
                    ? CharacterApprovalMutationStatus.Replayed
                    : CharacterApprovalMutationStatus.Conflict,
                existing);
        }

        var approval = new CompanyCharacterApproval(
            Guid.NewGuid(),
            companyId,
            accountProfileId,
            lodestone,
            crafterId,
            approvedByActorId.Trim(),
            timeProvider.GetUtcNow(),
            source,
            null,
            null);
        try
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = $"""
                INSERT INTO company_character_approvals ({ApprovalColumns})
                VALUES (
                    $approvalId, $companyId, $accountProfileId, $lodestone, $crafterId,
                    $actor, $approvedAtUtc, $source, NULL, NULL);
                """;
            command.Parameters.AddWithValue("$approvalId", approval.ApprovalId.ToString("D"));
            command.Parameters.AddWithValue("$companyId", companyId.ToString());
            command.Parameters.AddWithValue("$accountProfileId", accountProfileId.ToString("D"));
            command.Parameters.AddWithValue("$lodestone", lodestone);
            command.Parameters.AddWithValue("$crafterId", crafterId.ToString("D"));
            command.Parameters.AddWithValue("$actor", approval.ApprovedByActorId);
            command.Parameters.AddWithValue("$approvedAtUtc", approval.ApprovedAtUtc.ToString("O"));
            command.Parameters.AddWithValue("$source", ToStorage(source));
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        catch (SqliteException exception) when (exception.SqliteErrorCode == SqliteConstraintError)
        {
            // The active-character unique index is the final arbiter: another approval
            // for this character won, so report it instead of writing.
            var winner = await LoadActiveCharacterApprovalAsync(
                connection,
                transaction,
                companyId,
                lodestone,
                cancellationToken);
            if (winner == null)
            {
                throw;
            }
            await transaction.CommitAsync(cancellationToken);
            return new CharacterApprovalMutationResult(
                winner.AccountProfileId == accountProfileId
                    ? CharacterApprovalMutationStatus.Replayed
                    : CharacterApprovalMutationStatus.Conflict,
                winner);
        }
        await transaction.CommitAsync(cancellationToken);
        return new CharacterApprovalMutationResult(CharacterApprovalMutationStatus.Applied, approval);
    }

    /// <summary>
    /// Every approval the company has made, oldest first; revoked ones only on request.
    /// </summary>
    public async Task<IReadOnlyList<CompanyCharacterApproval>> LoadCharacterApprovalsAsync(
        CompanyId companyId,
        bool includeRevoked,
        CancellationToken cancellationToken = default)
    {
        if (!includeRevoked)
        {
            return await LoadActiveCharacterApprovalsAsync(companyId, cancellationToken);
        }
        if (companyId.Value == Guid.Empty)
        {
            return [];
        }

        await using var connection = await OpenAsync(cancellationToken);
        await EnsureSchemaAsync(connection, cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT {ApprovalColumns}
            FROM company_character_approvals
            WHERE company_id = $companyId
            ORDER BY approved_at_utc, approval_id;
            """;
        command.Parameters.AddWithValue("$companyId", companyId.ToString());
        var approvals = new List<CompanyCharacterApproval>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            approvals.Add(ReadCharacterApproval(reader));
        }
        return approvals;
    }

    /// <summary>
    /// Removes an approval a commissioner confirmation reserved when that confirmation
    /// then failed to commit. This is not a revocation: the confirmation never happened,
    /// so no history row is kept. Only an unrevoked commissioner-confirmation row with
    /// exactly this id is removed; returns whether one was.
    /// </summary>
    public async Task<bool> DeleteReservedCharacterApprovalAsync(
        CompanyId companyId,
        Guid approvalId,
        CancellationToken cancellationToken = default)
    {
        if (companyId.Value == Guid.Empty || approvalId == Guid.Empty)
        {
            throw new ArgumentException("A valid approval reservation is required.");
        }

        await using var connection = await OpenAsync(cancellationToken);
        await EnsureSchemaAsync(connection, cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            DELETE FROM company_character_approvals
            WHERE company_id = $companyId AND approval_id = $approvalId
              AND revoked_at_utc IS NULL AND source = 'commissioner_confirmation';
            """;
        command.Parameters.AddWithValue("$companyId", companyId.ToString());
        command.Parameters.AddWithValue("$approvalId", approvalId.ToString("D"));
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    /// <summary>
    /// The only way an approval ends. The row is kept as history.
    /// </summary>
    public async Task<CharacterApprovalMutationResult> RevokeCharacterApprovalAsync(
        CompanyId companyId,
        Guid approvalId,
        string revokedByActorId,
        CancellationToken cancellationToken = default)
    {
        if (companyId.Value == Guid.Empty || approvalId == Guid.Empty ||
            string.IsNullOrWhiteSpace(revokedByActorId))
        {
            throw new ArgumentException("A valid approval revocation is required.");
        }

        await using var connection = await OpenAsync(cancellationToken);
        await EnsureSchemaAsync(connection, cancellationToken);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(
            IsolationLevel.Serializable,
            cancellationToken);
        CompanyCharacterApproval? existing;
        await using (var select = connection.CreateCommand())
        {
            select.Transaction = transaction;
            select.CommandText = $"""
                SELECT {ApprovalColumns}
                FROM company_character_approvals
                WHERE company_id = $companyId AND approval_id = $approvalId;
                """;
            select.Parameters.AddWithValue("$companyId", companyId.ToString());
            select.Parameters.AddWithValue("$approvalId", approvalId.ToString("D"));
            await using var reader = await select.ExecuteReaderAsync(cancellationToken);
            existing = await reader.ReadAsync(cancellationToken) ? ReadCharacterApproval(reader) : null;
        }
        if (existing == null)
        {
            await transaction.CommitAsync(cancellationToken);
            return new CharacterApprovalMutationResult(CharacterApprovalMutationStatus.NotFound);
        }
        if (existing.RevokedAtUtc != null)
        {
            await transaction.CommitAsync(cancellationToken);
            return new CharacterApprovalMutationResult(CharacterApprovalMutationStatus.Replayed, existing);
        }

        var revoked = existing with
        {
            RevokedAtUtc = timeProvider.GetUtcNow(),
            RevokedByActorId = revokedByActorId.Trim()
        };
        await using (var update = connection.CreateCommand())
        {
            update.Transaction = transaction;
            update.CommandText = """
                UPDATE company_character_approvals
                SET revoked_at_utc = $revokedAtUtc, revoked_by_actor_id = $actor
                WHERE company_id = $companyId AND approval_id = $approvalId AND revoked_at_utc IS NULL;
                """;
            update.Parameters.AddWithValue("$companyId", companyId.ToString());
            update.Parameters.AddWithValue("$approvalId", approvalId.ToString("D"));
            update.Parameters.AddWithValue("$revokedAtUtc", revoked.RevokedAtUtc!.Value.ToString("O"));
            update.Parameters.AddWithValue("$actor", revoked.RevokedByActorId);
            await update.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return new CharacterApprovalMutationResult(CharacterApprovalMutationStatus.Applied, revoked);
    }

    /// <summary>
    /// Points an active approval at the live crafter record for its character when the
    /// record it named is gone. Who is approved for which character never changes.
    /// </summary>
    public async Task<bool> RepointCharacterApprovalCrafterAsync(
        CompanyId companyId,
        Guid approvalId,
        Guid fromCrafterId,
        Guid toCrafterId,
        CancellationToken cancellationToken = default)
    {
        if (companyId.Value == Guid.Empty || approvalId == Guid.Empty ||
            fromCrafterId == Guid.Empty || toCrafterId == Guid.Empty)
        {
            throw new ArgumentException("A valid approval crafter repair is required.");
        }
        if (fromCrafterId == toCrafterId)
        {
            return false;
        }

        await using var connection = await OpenAsync(cancellationToken);
        await EnsureSchemaAsync(connection, cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE company_character_approvals
            SET crafter_id = $to
            WHERE company_id = $companyId AND approval_id = $approvalId
              AND crafter_id = $from AND revoked_at_utc IS NULL;
            """;
        command.Parameters.AddWithValue("$companyId", companyId.ToString());
        command.Parameters.AddWithValue("$approvalId", approvalId.ToString("D"));
        command.Parameters.AddWithValue("$from", fromCrafterId.ToString("D"));
        command.Parameters.AddWithValue("$to", toCrafterId.ToString("D"));
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    /// <summary>
    /// Binding events recorded as "bound" with the given evidence kind, including
    /// bindings that have since been replaced or removed.
    /// </summary>
    public async Task<IReadOnlyList<CrafterAccountBinding>> LoadCrafterBindingHistoryAsync(
        CompanyId companyId,
        CrafterAccountBindingEvidence evidence,
        CancellationToken cancellationToken = default)
    {
        if (companyId.Value == Guid.Empty)
        {
            return [];
        }

        await using var connection = await OpenAsync(cancellationToken);
        await EnsureSchemaAsync(connection, cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT company_id, legacy_crafter_id, account_profile_id, evidence_kind,
                   actor_profile_id, created_at_utc, created_at_utc
            FROM company_crafter_account_binding_events
            WHERE company_id = $companyId AND action = 'bound' AND evidence_kind = $evidenceKind
            ORDER BY created_at_utc, event_id;
            """;
        command.Parameters.AddWithValue("$companyId", companyId.ToString());
        command.Parameters.AddWithValue("$evidenceKind", ToStorage(evidence));
        var events = new List<CrafterAccountBinding>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            events.Add(ReadCrafterBinding(reader));
        }
        return events;
    }

    public static string? NormalizeApprovalLodestoneId(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static async Task<CompanyCharacterApproval?> LoadActiveCharacterApprovalAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        CompanyId companyId,
        string lodestone,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"""
            SELECT {ApprovalColumns}
            FROM company_character_approvals
            WHERE company_id = $companyId AND lodestone_character_id = $lodestone
              AND revoked_at_utc IS NULL;
            """;
        command.Parameters.AddWithValue("$companyId", companyId.ToString());
        command.Parameters.AddWithValue("$lodestone", lodestone);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadCharacterApproval(reader) : null;
    }

    private static async Task EnsureCharacterApprovalSchemaAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS company_character_approvals (
                approval_id TEXT PRIMARY KEY,
                company_id TEXT NOT NULL,
                account_profile_id TEXT NOT NULL,
                lodestone_character_id TEXT NOT NULL
                    CHECK(length(lodestone_character_id) > 0 AND lodestone_character_id = trim(lodestone_character_id)),
                crafter_id TEXT NOT NULL,
                approved_by_actor_id TEXT NOT NULL,
                approved_at_utc TEXT NOT NULL,
                source TEXT NOT NULL CHECK(source IN ('commissioner_confirmation', 'backfill')),
                revoked_at_utc TEXT NULL,
                revoked_by_actor_id TEXT NULL,
                CHECK((revoked_at_utc IS NULL) = (revoked_by_actor_id IS NULL))
            );

            CREATE UNIQUE INDEX IF NOT EXISTS ux_company_character_approvals_active_character
                ON company_character_approvals(company_id, lodestone_character_id)
                WHERE revoked_at_utc IS NULL;

            CREATE INDEX IF NOT EXISTS ix_company_character_approvals_crafter
                ON company_character_approvals(company_id, crafter_id);
            """;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static CompanyCharacterApproval ReadCharacterApproval(SqliteDataReader reader) =>
        new(
            Guid.Parse(reader.GetString(0)),
            ParseCompanyId(reader.GetString(1)),
            Guid.Parse(reader.GetString(2)),
            reader.GetString(3),
            Guid.Parse(reader.GetString(4)),
            reader.GetString(5),
            DateTimeOffset.Parse(reader.GetString(6), CultureInfo.InvariantCulture),
            ParseCharacterApprovalSource(reader.GetString(7)),
            reader.IsDBNull(8)
                ? null
                : DateTimeOffset.Parse(reader.GetString(8), CultureInfo.InvariantCulture),
            reader.IsDBNull(9) ? null : reader.GetString(9));

    private static string ToStorage(CharacterApprovalSource source) => source switch
    {
        CharacterApprovalSource.CommissionerConfirmation => "commissioner_confirmation",
        CharacterApprovalSource.Backfill => "backfill",
        _ => throw new ArgumentOutOfRangeException(nameof(source), source, null)
    };

    private static CharacterApprovalSource ParseCharacterApprovalSource(string value) => value switch
    {
        "commissioner_confirmation" => CharacterApprovalSource.CommissionerConfirmation,
        "backfill" => CharacterApprovalSource.Backfill,
        _ => throw new InvalidOperationException($"Unknown character approval source '{value}'.")
    };
}
