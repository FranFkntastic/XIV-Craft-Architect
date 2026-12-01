using System.Text;

using FFXIV_Craft_Architect.Core.Helpers;
using FFXIV_Craft_Architect.Core.Models;
using FFXIV_Craft_Architect.Core.Services;
using FFXIV_Craft_Architect.Core.Services.Interfaces;
using FFXIV_Craft_Architect.Web.Dialogs;
using FFXIV_Craft_Architect.Web.Services;
using FFXIV_Craft_Architect.Web.Services.ProfileHosting;
using FFXIV_Craft_Architect.Web.Services.TradeCompany;
using FFXIV_Craft_Architect.Web.Shared.TablePrimitives;

using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.JSInterop;

using MudBlazor;

namespace FFXIV_Craft_Architect.Web.Pages;

public partial class TradeOrders
{
    private IReadOnlyList<OrderAttentionGroup> BuildAttentionGroups(
        IEnumerable<TradeOrder> orders)
    {
        return orders
            .GroupBy(GetOrderAttentionKey)
            .OrderBy(group => GetAttentionSort(group.Key))
            .Select(group => new OrderAttentionGroup(
                group.Key,
                FormatAttentionGroup(group.Key),
                group.OrderByDescending(order => order.CommissionedAtUtc).ToArray()))
            .ToArray();
    }

    private bool OrderMatchesSearch(TradeOrder order)
    {
        if (string.IsNullOrWhiteSpace(_orderSearchText))
        {
            return true;
        }

        var query = _orderSearchText.Trim();
        return order.Title.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            FormatOrderCrafter(order).Contains(query, StringComparison.OrdinalIgnoreCase) ||
            (order.CompanyCommission == null
                ? FormatStatus(order.Status)
                : FormatWorkbenchStatus(order))
            .Contains(query, StringComparison.OrdinalIgnoreCase);
    }

    private bool ArchiveOrderMatchesSearch(ArchivedOrderRow order)
    {
        if (string.IsNullOrWhiteSpace(_orderSearchText))
        {
            return true;
        }

        var query = _orderSearchText.Trim();
        return order.Title.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            FormatRailStatusChip(order.Status).Contains(query, StringComparison.OrdinalIgnoreCase) ||
            order.OutputNames.Any(name => name.Contains(query, StringComparison.OrdinalIgnoreCase)) ||
            order.Order != null && OrderMatchesSearch(order.Order);
    }

    private async Task OnOrderSearchChangedAsync(string value)
    {
        _orderSearchText = value;
        _deepArchiveSearchCancellation?.Cancel();
        _deepArchiveSearchCancellation?.Dispose();
        _deepArchiveSearchCancellation = null;
        _deepArchiveMatches = [];
        _deepArchiveConnectionScopeId = null;
        _deepArchiveHasMore = false;
        _deepArchiveSearchError = null;
        _isSearchingDeepArchive = false;

        var query = value.Trim();
        if (query.Length < 2)
        {
            return;
        }

        var cancellation = new CancellationTokenSource();
        _deepArchiveSearchCancellation = cancellation;
        try
        {
            await Task.Delay(300, cancellation.Token);
            _isSearchingDeepArchive = true;
            await InvokeAsync(StateHasChanged);
            await FetchDeepArchivePageAsync(query, 0, append: false, cancellation.Token);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
        }
        catch
        {
            _deepArchiveSearchError = "Older order history is unavailable right now.";
        }
        finally
        {
            if (ReferenceEquals(_deepArchiveSearchCancellation, cancellation))
            {
                _isSearchingDeepArchive = false;
                if (!_isDisposed)
                {
                    await InvokeAsync(StateHasChanged);
                }
            }
        }
    }

    private async Task LoadMoreDeepArchiveAsync()
    {
        var query = _orderSearchText.Trim();
        if (!_deepArchiveHasMore || _isSearchingDeepArchive || query.Length < 2)
        {
            return;
        }
        _isSearchingDeepArchive = true;
        _deepArchiveSearchError = null;
        try
        {
            await FetchDeepArchivePageAsync(
                query,
                _deepArchiveMatches.Count,
                append: true,
                CancellationToken.None);
        }
        catch
        {
            _deepArchiveSearchError = "Older order history is unavailable right now.";
        }
        finally
        {
            _isSearchingDeepArchive = false;
        }
    }

    private async Task FetchDeepArchivePageAsync(
        string query,
        int offset,
        bool append,
        CancellationToken cancellationToken)
    {
        var connection = await ProfileSyncLocalState.LoadConnectionSettingsAsync();
        if (!connection.IsConfigured)
        {
            return;
        }
        var page = await ProfileHostClient.SearchDeepArchivedOrdersAsync(
            connection.HostUrl!,
            connection.AccessKey!,
            query,
            offset,
            20,
            cancellationToken);
        var current = await ProfileSyncLocalState.LoadConnectionSettingsAsync();
        if (!HasSameArchiveFetchAuthority(connection, current) ||
            !string.Equals(query, _orderSearchText.Trim(), StringComparison.Ordinal))
        {
            return;
        }
        _deepArchiveMatches = append
            ? _deepArchiveMatches
                .Concat(page.Orders)
                .GroupBy(record => record.OrderId)
                .Select(group => group.OrderByDescending(record => record.HostedRevision).First())
                .ToList()
            : page.Orders.ToList();
        _deepArchiveHasMore = page.HasMore;
        _deepArchiveConnectionScopeId = connection.ConnectionScopeId;
    }

    private string GetRailOrderClass(TradeOrder order)
    {
        return _selectedOrder?.Id == order.Id
            ? "trade-orders-rail-order is-selected"
            : "trade-orders-rail-order";
    }

    private string GetRailOrderClass(ArchivedOrderRow order)
    {
        return _selectedOrder?.Id == order.OrderId
            ? "trade-orders-rail-order is-selected"
            : "trade-orders-rail-order";
    }

    private string FormatOrderRailMeta(TradeOrder order)
    {
        if (IsIdentityOnlyOrder(order))
        {
            return "Saved order identity";
        }

        return $"{FormatOrderCrafter(order)} - {order.CommissionedAtUtc.ToLocalTime():yyyy-MM-dd}";
    }

    private string FormatRailStatusChip(TradeOrder order)
    {
        if (order.CompanyCommission != null)
        {
            return IsIdentityOnlyOrder(order)
                ? "Verifying"
                : FormatWorkbenchStatus(order);
        }

        if (order.Status == TradeOrderStatus.InProgress)
        {
            return "Work";
        }

        if (order.Status == TradeOrderStatus.AwaitingDelivery)
        {
            return "Deliver";
        }

        return order.Status switch
        {
            TradeOrderStatus.ReadyToAssign => "Draft",
            TradeOrderStatus.Assigned => "Pay",
            TradeOrderStatus.InProgress => "Work",
            TradeOrderStatus.AwaitingDelivery => "Deliver",
            TradeOrderStatus.ResolutionRequired => "Resolve",
            TradeOrderStatus.Completed => "Done",
            TradeOrderStatus.Canceled => "Canceled",
            _ => order.Status.ToString()
        };
    }

    private static string FormatRailStatusChip(TradeOrderStatus status) =>
        status switch
        {
            TradeOrderStatus.Completed => "Done",
            TradeOrderStatus.Canceled => "Canceled",
            _ => status.ToString()
        };

    private static string FormatArchiveOrderDate(ArchivedOrderRow order) =>
        $"{(order.DeepArchiveRecord == null ? string.Empty : "Older · ")}{order.CommissionedAtUtc.ToLocalTime():yyyy-MM-dd}";

    private static string FormatArchiveOrderOutputs(ArchivedOrderRow order) =>
        order.OutputNames.Count == 0
            ? "No requested outputs"
            : string.Join(", ", order.OutputNames);

    private bool IsFetchingArchiveOrder(Guid orderId) =>
        _fetchingArchiveOrderIds.Contains(orderId);

    private async Task OpenArchiveOrderAsync(ArchivedOrderRow row)
    {
        if (row.Order != null)
        {
            SelectOrder(row.Order);
            return;
        }
        if (row.SummaryRecord == null && row.DeepArchiveRecord == null ||
            !_fetchingArchiveOrderIds.Add(row.OrderId))
        {
            return;
        }

        try
        {
            var connection = await ProfileSyncLocalState.LoadConnectionSettingsAsync();
            if (!connection.IsConfigured)
            {
                throw new InvalidOperationException(
                    "Connect to the hosted profile before opening this archived order.");
            }
            var expectedScopeId = row.SummaryRecord?.ConnectionScopeId
                ?? _deepArchiveConnectionScopeId;
            if (!string.Equals(
                    connection.ConnectionScopeId,
                    expectedScopeId,
                    StringComparison.Ordinal))
            {
                return;
            }

            var envelope = await ProfileHostClient.GetObjectAsync(
                connection.HostUrl!,
                connection.AccessKey!,
                ProfileSyncCollections.TradeOrders,
                row.OrderId.ToString("D"),
                CancellationToken.None);
            var currentConnection = await ProfileSyncLocalState.LoadConnectionSettingsAsync();
            if (!HasSameArchiveFetchAuthority(connection, currentConnection))
            {
                return;
            }
            if (envelope == null)
            {
                await ArchiveSummaries.RemoveAsync(connection.ConnectionScopeId!, row.OrderId);
                Snackbar.Add(
                    "This archived order is no longer available on the profile host.",
                    Severity.Info);
                return;
            }
            if (!string.Equals(
                    envelope.Collection,
                    ProfileSyncCollections.TradeOrders,
                    StringComparison.Ordinal) ||
                !string.Equals(
                    envelope.ObjectId,
                    row.OrderId.ToString("D"),
                    StringComparison.OrdinalIgnoreCase) ||
                envelope.Deleted ||
                envelope.IsSummary)
            {
                throw new InvalidOperationException(
                    "The profile host returned an invalid archived order payload.");
            }

            await TradeOrderSyncAdapter.ApplyRemoteObjectAsync(
                envelope,
                CancellationToken.None);
            var hosted = HostedOrders.Get(row.OrderId);
            if (hosted is not { Deleted: false, Order: not null })
            {
                throw new InvalidOperationException(
                    "The archived order payload could not be adopted into this workspace.");
            }

            _orderHostedRevisions[row.OrderId] = hosted.ObjectRevision;
            SelectOrder(hosted.OwnerProjection?.Order ?? hosted.Order);
            ExpandGroupForOrder(hosted.Order);
        }
        catch (Exception ex)
        {
            Snackbar.Add(
                $"Could not open archived order. {ex.Message}",
                Severity.Warning);
        }
        finally
        {
            _fetchingArchiveOrderIds.Remove(row.OrderId);
        }
    }

    private static bool HasSameArchiveFetchAuthority(
        HostedProfileConnectionSettings captured,
        HostedProfileConnectionSettings current) =>
        string.Equals(
            captured.ConnectionScopeId,
            current.ConnectionScopeId,
            StringComparison.Ordinal) &&
        string.Equals(
            captured.ProfileScopeId,
            current.ProfileScopeId,
            StringComparison.OrdinalIgnoreCase);

    private static bool CanOpenCraftPlan(TradeOrder order)
    {
        return GetOrderRootItems(order).Any(item => item.Quantity > 0);
    }

    private static bool HasLinkedCraftPlan(TradeOrder order)
    {
        return !string.IsNullOrWhiteSpace(order.CraftPlanId);
    }

    private static bool HasMaterialBreakdown(TradeOrder order)
    {
        return TradeOrderWorkflow.GetProcurementEvidenceState(order).HasMaterials;
    }

    private static bool HasProcurementEvidence(TradeOrder order)
    {
        return TradeOrderWorkflow.GetProcurementEvidenceState(order).IsFullyPriced;
    }

    private bool IsPaymentReady(TradeOrder order)
    {
        return HasProcurementEvidence(order) &&
            TradeOrderWorkflow.IsPaymentReady(
                order,
                GetPayrollDraftForOrder(order),
                GetOrderEffectivePaymentPolicy(order));
    }

    private static string GetPipelineStageClass(bool isComplete, bool isWarning = false)
    {
        return isComplete
            ? "trade-orders-pipeline-stage is-complete"
            : isWarning
                ? "trade-orders-pipeline-stage is-warning"
                : "trade-orders-pipeline-stage";
    }

    private string GetSettlementStageLabel(TradeOrder order)
    {
        if (TradeOrderStatusWorkflow.IsArchived(order.Status))
        {
            return FormatStatus(order.Status);
        }

        if (order.Status == TradeOrderStatus.AwaitingDelivery)
        {
            return "Awaiting delivery review";
        }

        if (order.Status == TradeOrderStatus.InProgress)
        {
            return "Crafting";
        }

        return IsPaymentReady(order) ? "Payment calculated" : "Calculate payment";
    }

    private static string GetLinkedCraftPlanName(TradeOrder order)
    {
        if (!string.IsNullOrWhiteSpace(order.CraftPlanName))
        {
            return order.CraftPlanName;
        }

        return HasLinkedCraftPlan(order) ? "Linked craft plan" : "No linked plan";
    }

    private static string GetProcurementEvidenceLabel(TradeOrder order)
    {
        var evidence = TradeOrderWorkflow.GetProcurementEvidenceState(order);
        if (!evidence.HasMaterials)
        {
            return "No material breakdown";
        }

        return evidence.IsFullyPriced
            ? $"{evidence.PricedMaterialCount:N0} resolved supply lines"
            : $"{evidence.PricedMaterialCount:N0} of {evidence.MaterialCount:N0} supply lines resolved";
    }

    private static string FormatLinkedCraftPlanDate(TradeOrder order)
    {
        return order.CraftPlanSavedAtUtc.HasValue
            ? order.CraftPlanSavedAtUtc.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm")
            : "Not saved yet";
    }

    private string GetCraftPlanBuildButtonText(TradeOrder order)
    {
        if (_isSavingSelectedOrderCraftPlan)
        {
            return "Saving...";
        }

        if (!HasLinkedCraftPlan(order))
        {
            return "Build & Price";
        }

        return order.CraftPlanLinkKind == TradeOrderCraftPlanLinkKind.Unknown
            ? "Replace Linked Plan"
            : "Rebuild from Requested Outputs";
    }

    private static string GetLatestHistoryCue(TradeOrder order)
    {
        var latest = order.History
            .OrderByDescending(item => item.CreatedAtUtc)
            .FirstOrDefault();
        return latest == null
            ? "No history yet"
            : $"{latest.CreatedAtUtc.ToLocalTime():yyyy-MM-dd HH:mm} - {latest.Note}";
    }

    private void SelectOrder(TradeOrder order)
    {
        var isSameOrder = _selectedOrder?.Id == order.Id;
        var isSameLinkedPlan = isSameOrder &&
            !string.IsNullOrWhiteSpace(_selectedOrder?.CraftPlanId) &&
            string.Equals(_selectedOrder.CraftPlanId, order.CraftPlanId, StringComparison.Ordinal) &&
            _selectedOrder.CraftPlanSavedAtUtc == order.CraftPlanSavedAtUtc;
        if (order.CompanyCommission == null)
        {
            CommissionOperations.DismissLinkedProjectionForLocalOrder(order.Id);
        }
        _selectedLocalHostedCollision = null;
        if (!isSameLinkedPlan)
        {
            InvalidateSelectedOrderPlanRestoration();
            ClearLiveProcurementSnapshot();
        }
        _selectedOrderPlanRestoreError = null;
        _selectedOrder = order;
        ReplaceRailOrderWithHostedProjection(order);
        _selectedOrderProjectionRevision = HostedOrders.Get(order.Id)?.ObjectRevision;
        _pendingSelectedOrderProjection = null;
        _pendingImport = null;
        _showNewOrderPanel = false;
        if (!isSameOrder)
        {
            _activeOpsTab = 0;
            if (_pendingNotificationNavigation?.OrderId != order.Id)
            {
                _focusedTimelineEventId = null;
                _pendingTimelineFocusEventId = null;
            }
        }
        _detailTitle = order.Title;
        _detailStatus = order.Status;
        _detailNotes = order.Notes;
        var paymentTiming = order.CompanyCommission?.CurrentTerms.Payment;
        _selectedOrderPaymentSchedule = paymentTiming?.Schedule ?? order.PaymentSchedule;
        _selectedOrderCustomPaymentTerms = paymentTiming?.CustomTerms ?? order.CustomPaymentTerms ?? string.Empty;
        _selectedOrderPaymentTermsDirty = false;
        _selectedOrderOutputEditors = TradeRequestedOrderEditorMapper.FromOrder(order);
        _selectedOrderOutputSearchQuery = string.Empty;
        _selectedOrderOutputSearchResults = [];
        _manualNote = string.Empty;
        PrepareCommissionDraft(order);
        PrepareCompanyCommissionEditor(order);
        AppState.SelectTradeOrder(order.Id);
        PersistSelectedOrderInNavigation(order.Id);
        ScheduleSelectedOrderPlanRestoration();
    }

    /// <summary>
    /// When a company commission is selected from its hosted projection, swap that projection into
    /// the rail list so the rail cannot keep rendering a stale local copy. Only the exact hosted
    /// instance is adopted; derived work packages (terms revision) never reach the rail.
    /// </summary>
    private void ReplaceRailOrderWithHostedProjection(TradeOrder order)
    {
        if (order.CompanyCommission == null ||
            HostedOrders.Get(order.Id) is not { Deleted: false, Order: not null } hosted ||
            (!ReferenceEquals(order, hosted.OwnerProjection?.Order) &&
             !ReferenceEquals(order, hosted.Order)))
        {
            return;
        }

        var index = _orders.FindIndex(item => item.Id == order.Id);
        if (index >= 0 && !ReferenceEquals(_orders[index], order))
        {
            _orders[index] = order;
        }
    }

    private void ScheduleSelectedCommissionOwnerRefresh(TradeOrder order)
    {
        if (_selectedCommissionOwnerRefreshOrderId == order.Id &&
            _selectedCommissionOwnerRefreshCancellation is { IsCancellationRequested: false })
        {
            return;
        }

        InvalidateSelectedCommissionOwnerRefresh();
        var snapshot = HostedOrders.Get(order.Id);
        if (order.CompanyCommission == null ||
            snapshot == null ||
            !HostedOrderSyncCoordinator.NeedsOwnerAdoption(snapshot))
        {
            return;
        }

        var cancellation = new CancellationTokenSource();
        _selectedCommissionOwnerRefreshCancellation = cancellation;
        _selectedCommissionOwnerRefreshOrderId = order.Id;
        _ = RefreshSelectedCommissionOwnerAsync(order, cancellation);
    }

    private async Task RefreshSelectedCommissionOwnerAsync(
        TradeOrder order,
        CancellationTokenSource cancellation)
    {
        try
        {
            // Let the requesting surface render before authenticated owner work begins.
            await Task.Delay(150, cancellation.Token);
            await HostedOrderSync.RefreshOwnerProjectionAsync(
                order.Id,
                cancellation.Token);
            if (!_isDisposed &&
                !cancellation.IsCancellationRequested &&
                _selectedOrder?.Id == order.Id)
            {
                await InvokeAsync(StateHasChanged);
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
        }
        finally
        {
            var refreshCompleted = false;
            if (ReferenceEquals(_selectedCommissionOwnerRefreshCancellation, cancellation))
            {
                _selectedCommissionOwnerRefreshCancellation = null;
                _selectedCommissionOwnerRefreshOrderId = null;
                refreshCompleted = true;
            }
            cancellation.Dispose();
            if (refreshCompleted && !_isDisposed)
            {
                await InvokeAsync(StateHasChanged);
            }
        }
    }

    private bool IsSelectedCommissionOwnerRefreshPending =>
        _selectedOrder != null &&
        _selectedCommissionOwnerRefreshOrderId == _selectedOrder.Id &&
        _selectedCommissionOwnerRefreshCancellation is { IsCancellationRequested: false };

    private void InvalidateSelectedCommissionOwnerRefresh()
    {
        var cancellation = _selectedCommissionOwnerRefreshCancellation;
        _selectedCommissionOwnerRefreshCancellation = null;
        _selectedCommissionOwnerRefreshOrderId = null;
        cancellation?.Cancel();
    }

    private bool IsSelectedOrderArchived => _selectedOrder != null && TradeOrderStatusWorkflow.IsArchived(_selectedOrder.Status);

    private async Task SelectPendingNavigationOrderAsync()
    {
        if (_isResolvingPendingNotificationNavigation)
        {
            _pendingNotificationNavigationRetryRequested = true;
            return;
        }

        _isResolvingPendingNotificationNavigation = true;
        try
        {
            do
            {
                _pendingNotificationNavigationRetryRequested = false;
                await SelectPendingNavigationOrderCoreAsync();
            }
            while (_pendingNotificationNavigationRetryRequested &&
                   _pendingNotificationNavigation != null);
        }
        finally
        {
            _isResolvingPendingNotificationNavigation = false;
        }
    }

    private async Task SelectPendingNavigationOrderCoreAsync()
    {
        if (_pendingNotificationNavigation is not { } hint)
        {
            return;
        }

        if (_showNewOrderPanel)
        {
            _pendingNotificationNavigation = null;
            return;
        }
        if (hint.ActivityId.HasValue && !OrderRestoreState.ShowsCompleteProjection)
        {
            return;
        }
        if (hint.ActivityId.HasValue &&
            !await CommissionOperations.CanResolveNotificationNavigationAsync())
        {
            return;
        }
        _pendingNotificationNavigation = null;

        var visibleOrders = VisibleOrders
            .Concat(DeviceOnlyOrders)
            .GroupBy(order => order.Id)
            .Select(group => group.First())
            .ToArray();
        TradeOrderNotificationNavigationResolution resolution;
        if (hint.ActivityId.HasValue &&
            hint.IsValid &&
            hint.OrderId is { } notificationOrderId &&
            _companyProfile != null)
        {
            var fresh = await CommissionOperations.ResolveNotificationNavigationAsync(
                notificationOrderId);
            resolution = fresh == null
                ? new(TradeOrderNotificationNavigationStatus.Unavailable)
                : TradeOrderNotificationNavigation.Resolve(hint, [fresh.Order]);
        }
        else
        {
            resolution = TradeOrderNotificationNavigation.Resolve(
                hint,
                visibleOrders);
        }
        if (resolution.Status != TradeOrderNotificationNavigationStatus.Resolved ||
            resolution.Order == null)
        {
            _selectedOrder = null;
            _selectedOrderProjectionRevision = null;
            _focusedTimelineEventId = null;
            _pendingTimelineFocusEventId = null;
            AppState.SelectTradeOrder(null);
            ClearSelectedOrderNavigation();
            Snackbar.Add("Linked commission activity is unavailable.", Severity.Info);
            return;
        }

        SelectOrder(resolution.Order);
        ExpandGroupForOrder(resolution.Order);
        if (resolution.ActivityEventId is { } activityEventId)
        {
            _activeOpsTab = TimelineTabIndex;
            _focusedTimelineEventId = activityEventId;
            _pendingTimelineFocusEventId = activityEventId;
            PersistSelectedOrderInNavigation(resolution.Order.Id);
        }
    }

    private bool IsAttentionGroupCollapsed(string key)
    {
        return _collapsedAttentionGroups.Contains(key);
    }

    private void ToggleAttentionGroup(string key)
    {
        if (!_collapsedAttentionGroups.Add(key))
        {
            _collapsedAttentionGroups.Remove(key);
        }
    }

    private bool _isSweepingArchiveToDeepStorage;

    private bool CanSweepArchiveToDeepStorage =>
        _companyProfile != null &&
        ProfileSync.CurrentStatus.IsConnected &&
        ProfileSync.CurrentStatus.HostReachable &&
        ArchivedOrders.Count > 0;

    private void ToggleArchiveGroup()
    {
        _isArchiveCollapsed = !_isArchiveCollapsed;
    }

    private async Task MoveArchivedOrdersToDeepStorageAsync()
    {
        if (_isSweepingArchiveToDeepStorage || !CanSweepArchiveToDeepStorage)
        {
            return;
        }

        var confirmed = await DialogService.ShowMessageBox(
            "Move archive to deep storage",
            $"Move {ArchivedOrders.Count:N0} archived order(s) out of the Archive list into deep storage? They will remain searchable from the Orders search box.",
            yesText: "Move to deep storage",
            cancelText: "Cancel");
        if (confirmed != true)
        {
            return;
        }

        _isSweepingArchiveToDeepStorage = true;
        try
        {
            var result = await ProfileSync.SweepArchivedOrdersToDeepArchiveAsync(
                olderThanDays: 0,
                companyProfileId: _companyProfile?.Id);
            if (result.Moved > 0)
            {
                await LoadAsync();
            }

            if (result.Moved > 0 && result.Conflicts == 0)
            {
                Snackbar.Add(
                    $"Moved {result.Moved:N0} archived order(s) to deep storage.",
                    Severity.Success);
            }
            else if (result.Moved > 0)
            {
                Snackbar.Add(
                    $"Moved {result.Moved:N0} archived order(s) to deep storage; {result.Conflicts:N0} changed during the sweep and stayed in Archive.",
                    Severity.Warning);
            }
            else if (result.Conflicts > 0)
            {
                Snackbar.Add(
                    $"No archived orders moved ({result.Conflicts:N0} changed during the sweep). Try again.",
                    Severity.Warning);
            }
            else
            {
                Snackbar.Add("No hosted archived orders needed moving to deep storage.", Severity.Info);
            }
        }
        catch (Exception ex)
        {
            Snackbar.Add($"Could not move archived orders to deep storage: {ex.Message}", Severity.Error);
        }
        finally
        {
            _isSweepingArchiveToDeepStorage = false;
        }
    }

    private void ToggleDeviceOnlyGroup()
    {
        _isDeviceOnlyCollapsed = !_isDeviceOnlyCollapsed;
    }

    private void ExpandGroupForOrder(TradeOrder order)
    {
        if (IsDeviceOnlyOrder(order))
        {
            _isDeviceOnlyCollapsed = false;
            return;
        }

        if (IsOrderArchivedForAttention(order))
        {
            _isArchiveCollapsed = false;
            return;
        }

        _collapsedAttentionGroups.Remove(GetOrderAttentionKey(order));
    }

    private sealed record ArchivedOrderRow(
        Guid OrderId,
        string Title,
        TradeOrderStatus Status,
        DateTime CommissionedAtUtc,
        IReadOnlyList<string> OutputNames,
        TradeOrder? Order,
        TradeOrderArchiveSummaryRecord? SummaryRecord,
        TradeOrderDeepArchiveRecord? DeepArchiveRecord);

    private bool IsOrderArchivedForAttention(TradeOrder order)
    {
        return TradeCommissionOperationsPresentation.IsArchivedForAttention(
            order,
            CommissionOperations.GetForOrder(order.Id));
    }

    private string GetOrderAttentionKey(TradeOrder order)
    {
        if (CommissionOperations.GetForOrder(order.Id) is { } projection)
        {
            return TradeCommissionOperationsPresentation.GetAttentionGroup(projection);
        }

        if (order.CompanyCommission != null)
        {
            return TradeCommissionOperationsPresentation.GetAttentionGroup(order);
        }

        return order.Status switch
        {
            TradeOrderStatus.ReadyToAssign => TradeCommissionOperationsPresentation.OpenAttention,
            TradeOrderStatus.Assigned => TradeCommissionOperationsPresentation.PreWorkAttention,
            TradeOrderStatus.InProgress => TradeCommissionOperationsPresentation.WorkAttention,
            TradeOrderStatus.AwaitingDelivery => TradeCommissionOperationsPresentation.DeliveryAttention,
            TradeOrderStatus.ResolutionRequired => TradeCommissionOperationsPresentation.ResolutionAttention,
            _ => TradeCommissionOperationsPresentation.OpenAttention
        };
    }

    private static int GetAttentionSort(string key) =>
        key switch
        {
            TradeCommissionOperationsPresentation.SyncAttention => 0,
            TradeCommissionOperationsPresentation.ResolutionAttention => 1,
            TradeCommissionOperationsPresentation.ClaimAttention => 2,
            TradeCommissionOperationsPresentation.PreWorkAttention => 3,
            TradeCommissionOperationsPresentation.DeliveryAttention => 4,
            TradeCommissionOperationsPresentation.WorkAttention => 5,
            _ => 6
        };

    private static string FormatAttentionGroup(string key) =>
        key switch
        {
            TradeCommissionOperationsPresentation.SyncAttention => "Needs Attention",
            TradeCommissionOperationsPresentation.ResolutionAttention => "Manual resolution",
            TradeCommissionOperationsPresentation.ClaimAttention => "Claim / Identity Review",
            TradeCommissionOperationsPresentation.PreWorkAttention => "Needs prerequisites",
            TradeCommissionOperationsPresentation.DeliveryAttention => "Awaiting delivery review",
            TradeCommissionOperationsPresentation.WorkAttention => "Crafting",
            _ => "Open"
        };

    private bool SelectOrderAfterReload(Guid orderId, string missingMessage)
    {
        var localOrder = _orders.FirstOrDefault(order => order.Id == orderId);
        var preferLocal = localOrder?.CompanyCommission == null &&
            (FindOrderConflict(orderId) != null || IsOrderPending(orderId));
        var reloadedOrder = preferLocal
            ? localOrder
            : VisibleOrders.FirstOrDefault(order => order.Id == orderId) ??
              DeviceOnlyOrders.FirstOrDefault(order =>
                  order.Id == orderId && order.CompanyCommission == null);
        if (reloadedOrder == null)
        {
            _selectedOrder = null;
            _selectedOrderProjectionRevision = null;
            _manualNote = string.Empty;
            if (AppState.SelectedTradeOrderId == orderId)
            {
                AppState.SelectTradeOrder(null);
            }

            Snackbar.Add(missingMessage, Severity.Warning);
            return false;
        }

        SelectOrder(reloadedOrder);
        if (preferLocal)
        {
            _selectedLocalHostedCollision = HostedOrders.Get(orderId);
        }
        ExpandGroupForOrder(reloadedOrder);
        return true;
    }

    private void PersistSelectedOrderInNavigation(Guid orderId)
    {
        var current = NavigationManager.ToAbsoluteUri(NavigationManager.Uri);
        var activityId = _focusedTimelineEventId.HasValue &&
            _selectedOrder?.Id == orderId
                ? _focusedTimelineEventId
                : null;
        var target = new Uri(
            current,
            TradeOrderNotificationNavigation.BuildPath(orderId, activityId));
        if (!string.Equals(current.PathAndQuery, target.PathAndQuery, StringComparison.Ordinal))
        {
            NavigationManager.NavigateTo(target.PathAndQuery, replace: true);
        }
    }

    private void ClearSelectedOrderNavigation()
    {
        var current = NavigationManager.ToAbsoluteUri(NavigationManager.Uri);
        if (!string.IsNullOrWhiteSpace(current.Query))
        {
            NavigationManager.NavigateTo(current.AbsolutePath, replace: true);
        }
    }

}

public sealed record TradeOrderNotificationNavigationHint(
    bool HasHint,
    bool IsValid,
    Guid? OrderId,
    Guid? ActivityId)
{
    public static TradeOrderNotificationNavigationHint ForOrder(Guid orderId) =>
        new(true, orderId != Guid.Empty, orderId, null);
}

public enum TradeOrderNotificationNavigationStatus
{
    NoHint,
    Unavailable,
    Resolved
}

public sealed record TradeOrderNotificationNavigationResolution(
    TradeOrderNotificationNavigationStatus Status,
    TradeOrder? Order = null,
    Guid? ActivityEventId = null);

public static class TradeOrderNotificationNavigation
{
    public static TradeOrderNotificationNavigationHint Parse(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);
        string? orderValue = null;
        string? activityValue = null;
        var hasHint = false;
        var invalid = false;
        foreach (var pair in uri.Query
                     .TrimStart('?')
                     .Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = pair.Split('=', 2);
            if (parts.Length != 2)
            {
                continue;
            }

            string name;
            string value;
            try
            {
                name = Uri.UnescapeDataString(parts[0]);
                value = Uri.UnescapeDataString(parts[1]);
            }
            catch (UriFormatException)
            {
                invalid = true;
                continue;
            }

            if (string.Equals(name, "orderId", StringComparison.OrdinalIgnoreCase))
            {
                hasHint = true;
                invalid |= orderValue != null;
                orderValue = value;
            }
            else if (string.Equals(name, "activityId", StringComparison.OrdinalIgnoreCase))
            {
                hasHint = true;
                invalid |= activityValue != null;
                activityValue = value;
            }
        }

        if (!hasHint)
        {
            return new(false, true, null, null);
        }

        var hasOrder = Guid.TryParse(orderValue, out var orderId) &&
            orderId != Guid.Empty;
        var activityId = Guid.Empty;
        var hasActivity = activityValue == null ||
            Guid.TryParse(activityValue, out activityId) &&
            activityId != Guid.Empty;
        return new(
            true,
            !invalid && hasOrder && hasActivity,
            hasOrder ? orderId : null,
            activityValue != null && hasActivity ? activityId : null);
    }

    public static TradeOrderNotificationNavigationResolution Resolve(
        TradeOrderNotificationNavigationHint hint,
        IEnumerable<TradeOrder> authorizedOrders)
    {
        ArgumentNullException.ThrowIfNull(hint);
        ArgumentNullException.ThrowIfNull(authorizedOrders);
        if (!hint.HasHint)
        {
            return new(TradeOrderNotificationNavigationStatus.NoHint);
        }
        if (!hint.IsValid || hint.OrderId is not { } orderId)
        {
            return new(TradeOrderNotificationNavigationStatus.Unavailable);
        }

        var order = authorizedOrders.FirstOrDefault(item => item.Id == orderId);
        if (order == null)
        {
            return new(TradeOrderNotificationNavigationStatus.Unavailable);
        }

        if (hint.ActivityId is not { } activityId)
        {
            return new(TradeOrderNotificationNavigationStatus.Resolved, order);
        }

        return order.CompanyCommission?.Activity.Any(item => item.EventId == activityId) == true
            ? new(
                TradeOrderNotificationNavigationStatus.Resolved,
                order,
                activityId)
            : new(TradeOrderNotificationNavigationStatus.Unavailable);
    }

    public static string BuildPath(Guid orderId, Guid? activityId = null)
    {
        if (orderId == Guid.Empty || activityId == Guid.Empty)
        {
            throw new ArgumentException("Navigation identities cannot be empty.");
        }

        return activityId.HasValue
            ? $"/trade/orders?orderId={orderId:D}&activityId={activityId.Value:D}"
            : $"/trade/orders?orderId={orderId:D}";
    }
}
