using System.Text.Json;
using FFXIV_Craft_Architect.Core.Models;
using FFXIV_Craft_Architect.Core.Services;
using FFXIV_Craft_Architect.LodestoneLookup.Services.TradeCompanies;

namespace FFXIV_Craft_Architect.LodestoneLookup.Services.Discord;

public sealed record DiscordCanonicalOrderProjection(
    TradeOrder Order,
    TradeCompanyRecordEnvelope Envelope);

public sealed class DiscordCompanyOrderAdapter
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly ProfileHostedTradeCompanyService _companies;

    public DiscordCompanyOrderAdapter(ProfileHostedTradeCompanyService companies)
    {
        _companies = companies;
    }

    public async Task<DiscordCanonicalOrderProjection?> LoadOrderAsync(
        TradeCompanyAccessContext access,
        Guid orderId,
        CancellationToken cancellationToken = default)
    {
        ValidateAccess(access);
        if (orderId == Guid.Empty)
        {
            throw new ArgumentException("Order IDs cannot be empty.", nameof(orderId));
        }

        var envelope = await _companies.LoadRecordAsync(
            access,
            TradeCompanyRecordKinds.Order,
            orderId.ToString("D"),
            cancellationToken);
        if (envelope == null)
        {
            return null;
        }

        var order = Deserialize<TradeOrder>(envelope, "Trade order");
        if (order.Id != orderId)
        {
            throw new InvalidOperationException(
                "The canonical Trade order payload does not match its record identity.");
        }
        return new DiscordCanonicalOrderProjection(order, envelope);
    }

    private static T Deserialize<T>(
        TradeCompanyRecordEnvelope envelope,
        string description)
    {
        try
        {
            return JsonSerializer.Deserialize<T>(envelope.PayloadJson, JsonOptions)
                ?? throw new InvalidOperationException($"{description} payload is empty.");
        }
        catch (JsonException exception)
        {
            throw new InvalidOperationException(
                $"{description} payload is not valid canonical JSON.",
                exception);
        }
    }

    private static void ValidateAccess(TradeCompanyAccessContext access)
    {
        if (access.CompanyId == default ||
            access.GrantId == Guid.Empty)
        {
            throw new InvalidOperationException(
                "Canonical company access is incomplete.");
        }
    }

}
