using System.Text;

using FFXIV_Craft_Architect.Core.Helpers;
using FFXIV_Craft_Architect.Core.Models;
using FFXIV_Craft_Architect.Core.Services;
using FFXIV_Craft_Architect.Core.Services.Interfaces;
using FFXIV_Craft_Architect.Web.Dialogs;
using FFXIV_Craft_Architect.Web.Services;
using FFXIV_Craft_Architect.Web.Shared.TablePrimitives;

using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.JSInterop;

using MudBlazor;

namespace FFXIV_Craft_Architect.Web.Pages;

public partial class TradeOrders
{
    // A canonical commission exists for drafts too; only a non-draft one is published.
    private bool IsCommissionPublished =>
        (SelectedCanonicalCommission ?? _selectedOrder?.CompanyCommission) is { } commission &&
        commission.PublicMetadata.ViewState != CompanyCommissionPublicViewState.Draft;

    private bool HasAgreedPaymentTerms => HasCanonicalCommission && !IsEditingCommissionTermsRevision &&
        (SelectedCanonicalCommission ?? _selectedOrder?.CompanyCommission)?.PublicMetadata.ViewState != CompanyCommissionPublicViewState.Draft;

    private TradePayrollWorkflowDraft? GetPayrollDraftForOrder(TradeOrder order)
    {
        return _payrollDrafts.FirstOrDefault(draft =>
                !string.IsNullOrWhiteSpace(order.PayrollDraftId) &&
                string.Equals(draft.Id, order.PayrollDraftId, StringComparison.OrdinalIgnoreCase))
            ?? _payrollDrafts.FirstOrDefault(draft => draft.OrderId == order.Id);
    }

    private static string FormatMaterialCost(TradeCommissionPaymentMaterial material)
    {
        if (string.Equals(
            material.EvidenceSource,
            TradeOrderWorkflow.OnHandEvidenceSource,
            StringComparison.OrdinalIgnoreCase))
        {
            return FormatGilAllowZero(0);
        }

        if (material.UnitCost <= 0 || material.TotalCost <= 0)
        {
            return "Not priced";
        }

        return FormatGil(material.TotalCost);
    }

    private static string FormatMaterialUnitCost(TradeCommissionPaymentMaterial material)
    {
        if (string.Equals(
            material.EvidenceSource,
            TradeOrderWorkflow.OnHandEvidenceSource,
            StringComparison.OrdinalIgnoreCase))
        {
            return "Existing stock";
        }

        return material.UnitCost > 0 ? FormatGil(material.UnitCost) : "Not priced";
    }

    private static string FormatPaymentContract(TradePaymentContractMode mode)
    {
        return TradeOrderPaymentCopyFormatter.FormatPaymentContract(mode);
    }

    private static string FormatPaymentBreakdown(TradePaymentContractBreakdown breakdown)
    {
        return TradeOrderPaymentCopyFormatter.FormatPaymentBreakdown(breakdown);
    }

    private static string FormatCraftLaborBasis(TradePaymentContractBreakdown breakdown)
    {
        return TradeOrderPaymentDisplayFormatter.FormatCraftLaborBasis(breakdown);
    }

    private static string FormatMaterialQuoteProvenance(TradeMaterialQuote? quote)
    {
        if (quote == null)
        {
            return "Route quote unavailable";
        }

        var state = quote.IsLocked
            ? $"locked {quote.LockedAtUtc!.Value.ToLocalTime():g}"
            : $"priced {quote.QuotedAtUtc.ToLocalTime():g}";
        return $"{quote.WorldStops:N0} worlds · {state} · policy {quote.PolicyFingerprint}";
    }

    private static string FormatDeliveryHandoffMethod(CompanyCommissionDeliveryHandoffMethod method) =>
        method switch
        {
            CompanyCommissionDeliveryHandoffMethod.Mail => "Mail",
            CompanyCommissionDeliveryHandoffMethod.CompanyRepresentative => "Company representative",
            _ => "Other handoff"
        };

    private static string FormatMaterialPaymentImpact(TradeCommissionPaymentMaterial material,
        TradeMaterialQuote? quote, bool showAgreed)
    {
        return TradeOrderPaymentDisplayFormatter.FormatMaterialPaymentImpact(
            material, quote, requireQuotedCash: showAgreed);
    }

    private static string FormatResponsibility(CommissionMaterialResponsibility responsibility)
    {
        return responsibility == CommissionMaterialResponsibility.Provided
            ? "Company supplies"
            : "Crafter supplies";
    }

    private static string FormatGil(decimal value)
    {
        return value > 0 ? $"{value:N0} gil" : "Not priced";
    }

    private static string FormatGilAllowZero(decimal value)
    {
        return value >= 0 ? $"{value:N0} gil" : "Not priced";
    }

    private TradeOrderPaymentCopyContext CreateOrderPaymentCopyContext(TradeOrder order)
    {
        var crafterLabel = FormatOrderCrafter(order);
        var canonicalTerms = (_selectedOrder?.Id == order.Id ? SelectedCanonicalCommission : null)
            ?.CurrentTerms ?? order.CompanyCommission?.CurrentTerms;
        if (_selectedOrder?.Id == order.Id && IsEditingCommissionTermsRevision)
        {
            canonicalTerms = null;
        }

        if (canonicalTerms != null)
        {
            order = CreateCanonicalTermsWorkPackage(order, canonicalTerms);
        }
        var responsibilities = canonicalTerms == null
            ? _selectedOrder?.Id == order.Id ? GetSelectedOrderResponsibilityProjection() : GetPayrollDraftForOrder(order)
            : new TradePayrollWorkflowDraft
            {
                Responsibilities = canonicalTerms.Materials.Select(material => new TradePayrollResponsibilityLine(
                    material.ItemId, material.RequiresHq, material.Responsibility)).ToArray()
            };
        var summary = TradeCommissionPaymentSummary.FromOrder(
            order,
            responsibilities,
            GetOrderEffectivePaymentPolicy(order));
        return new TradeOrderPaymentCopyContext(
            order.Title,
            crafterLabel,
            GetOrderRootItems(order)
                .Select(item => new TradeOrderPaymentOutput(item.Name, item.Quantity, item.MustBeHq))
                .ToArray(),
            new TradeOrderPaymentProvenance(
                order.SourceSnapshot.SourcePlanName,
                order.SourceSnapshot.CostBasis,
                order.SourceSnapshot.MarketFetchScope,
                order.SourceSnapshot.DataCenter,
                order.SourceSnapshot.Region,
                order.SourceSnapshot.RequestedDataCenters,
                order.SourceSnapshot.ImportedAtUtc,
                order.SourceSnapshot.MaterialQuote),
            summary,
            canonicalTerms?.Payment,
            IsDraftTerms: canonicalTerms != null &&
                (SelectedCanonicalCommission ?? order.CompanyCommission)?.PublicMetadata.ViewState == CompanyCommissionPublicViewState.Draft);
    }

    private async Task CopyTextToClipboardAsync(string text, string successMessage)
    {
        try
        {
            await JSRuntime.InvokeVoidAsync("navigator.clipboard.writeText", text);
            Snackbar.Add(successMessage, Severity.Success);
        }
        catch
        {
            Snackbar.Add("Failed to copy to clipboard.", Severity.Error);
        }
    }

    private sealed record OrderAttentionGroup(
        string Key,
        string Label,
        IReadOnlyList<TradeOrder> Orders);

    private readonly record struct LiveProcurementKey(
        Guid OrderId,
        string PlanId,
        long Revision,
        string MaterialPolicyFingerprint,
        string RoutePaymentFingerprint,
        string ResponsibilityFingerprint);

    private enum TradeOrderProcurementColumn
    {
        Item,
        Quantity,
        Source,
        Cost,
        Responsibility
    }

    private enum TradeOrderProcurementFilter
    {
        All,
        Attention,
        Crafter,
        Company
    }

    private sealed class RequestedOrderOutputEditor
    {
        public int ItemId { get; init; }
        public string Name { get; init; } = string.Empty;
        public int Quantity { get; set; } = 1;
        public bool MustBeHq { get; set; }
    }
}
