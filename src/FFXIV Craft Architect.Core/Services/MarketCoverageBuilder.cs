using FFXIV_Craft_Architect.Core.Models;

namespace FFXIV_Craft_Architect.Core.Services;

public static class MarketCoverageBuilder
{
    private const int DefaultCompactWorldCap = 2;
    private const int WideWorldCap = 5;
    private const int MinimumSupplementalQuantity = 20;
    private const decimal MinimumSupplementalRatio = 0.05m;

    public static MarketCoverageSet Build(DetailedShoppingPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);

        var candidates = new List<MarketCoverageOption>();
        candidates.AddRange(BuildSingleWorldCandidates(plan, MarketCoverageQualityPolicy.NqOrHq));
        candidates.AddRange(BuildSingleWorldCandidates(plan, MarketCoverageQualityPolicy.HqOnly));
        var nqOrHqListings = EnumerateMarketListings(plan, MarketCoverageQualityPolicy.NqOrHq);
        var hqListings = EnumerateMarketListings(plan, MarketCoverageQualityPolicy.HqOnly);
        candidates.AddRange(BuildSplitCandidates(plan, MarketCoverageQualityPolicy.NqOrHq, nqOrHqListings));
        candidates.AddRange(BuildSplitCandidates(plan, MarketCoverageQualityPolicy.HqOnly, hqListings));

        var singleWorld = candidates
            .Where(candidate => candidate.Tier == MarketCoverageTier.SingleWorld)
            .Where(candidate => candidate.QualityPolicy == MarketCoverageQualityPolicy.NqOrHq)
            .OrderBy(candidate => candidate.ExactNeededCost)
            .ThenBy(candidate => candidate.CashOutCost)
            .ThenBy(candidate => candidate.Friction.WorldCount)
            .FirstOrDefault();
        var compactSplit = candidates
            .Where(candidate => candidate.Tier == MarketCoverageTier.CompactSplit)
            .Where(candidate => candidate.QualityPolicy == MarketCoverageQualityPolicy.NqOrHq)
            .OrderBy(candidate => candidate.ExactNeededCost)
            .ThenBy(candidate => candidate.CashOutCost)
            .FirstOrDefault();
        var wideSplit = candidates
            .Where(candidate => candidate.Tier == MarketCoverageTier.WideSplit)
            .Where(candidate => candidate.QualityPolicy == MarketCoverageQualityPolicy.NqOrHq)
            .OrderBy(candidate => candidate.ExactNeededCost)
            .ThenBy(candidate => candidate.Friction.WorldCount)
            .FirstOrDefault();
        var cheapestObserved = candidates
            .Where(candidate => candidate.Tier == MarketCoverageTier.CheapestObserved)
            .Where(candidate => candidate.QualityPolicy == MarketCoverageQualityPolicy.NqOrHq)
            .OrderBy(candidate => candidate.ExactNeededCost)
            .FirstOrDefault();

        return new MarketCoverageSet(
            plan.ItemId,
            plan.Name,
            plan.QuantityNeeded,
            singleWorld,
            compactSplit,
            wideSplit,
            cheapestObserved,
            candidates);
    }

    /// <summary>
    /// Builds the cheapest-listings-first split that covers the plan's quantity using at most
    /// <paramref name="maxWorlds"/> worlds. Used when a caller's world-stop limit exceeds the
    /// fixed <see cref="WideWorldCap"/> so bounded routes between the wide cap and the caller's
    /// limit are not missed. Never default-eligible; returns null when no multi-world split fits.
    /// </summary>
    public static MarketCoverageOption? BuildBoundedSplit(
        DetailedShoppingPlan plan,
        int maxWorlds,
        MarketCoverageQualityPolicy qualityPolicy = MarketCoverageQualityPolicy.NqOrHq)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (maxWorlds < 2 || plan.QuantityNeeded <= 0)
        {
            return null;
        }

        var listings = EnumerateMarketListings(plan, qualityPolicy);
        if (!TryCoverAcrossWorlds(plan, qualityPolicy, maxWorlds, listings, out var selected))
        {
            return null;
        }

        var worldCount = selected
            .Select(listing => (listing.DataCenter, listing.WorldName))
            .Distinct()
            .Count();
        if (worldCount < 2)
        {
            return null;
        }

        // Tier labels mirror Build(): identical selections collapse onto the existing candidate id.
        var tier = worldCount <= WideWorldCap
            ? MarketCoverageTier.WideSplit
            : MarketCoverageTier.CheapestObserved;
        return CreateOption(plan, tier, qualityPolicy, isDefaultEligible: false, selected);
    }

    /// <summary>
    /// The fewer-worlds-versus-gil frontier of covering splits: for each world count from 2 up to
    /// <paramref name="maxWorlds"/> (every market world when null), the cheapest covering split
    /// found on that many worlds, buying whole listings cheapest first within the chosen worlds.
    /// Choosing the best set of k worlds is combinatorial, so three heuristics propose sets and
    /// the cheapest per count wins: the cheapest-listings-first walk capped at k worlds; backward
    /// elimination from the uncapped walk's worlds, dropping the world whose loss costs least;
    /// and forward selection, adding the world that covers the most for the least, which reaches
    /// small counts the cheapest listings alone cannot cover. A count that costs no less than a
    /// smaller one is dominated and omitted. Never default-eligible. Each heuristic is quadratic
    /// in the item's market worlds at worst, with one listing pass per evaluation.
    /// </summary>
    public static IReadOnlyList<MarketCoverageOption> BuildWorldCountSplits(
        DetailedShoppingPlan plan,
        int? maxWorlds,
        MarketCoverageQualityPolicy qualityPolicy = MarketCoverageQualityPolicy.NqOrHq)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var quantity = plan.QuantityNeeded;
        if (quantity <= 0 || maxWorlds is < 2)
        {
            return [];
        }

        var listings = EnumerateMarketListings(plan, qualityPolicy);
        var worldIndex = new Dictionary<(string DataCenter, string WorldName), int>();
        var worldOf = new int[listings.Count];
        for (var index = 0; index < listings.Count; index++)
        {
            var key = (listings[index].DataCenter, listings[index].WorldName);
            if (!worldIndex.TryGetValue(key, out var world))
            {
                world = worldIndex.Count;
                worldIndex.Add(key, world);
            }
            worldOf[index] = world;
        }

        var worldCount = worldIndex.Count;
        var limit = Math.Min(maxWorlds ?? worldCount, worldCount);
        if (limit < 2)
        {
            return [];
        }

        // Cheapest-first whole listings over the allowed worlds, at most `cap` of them in use.
        // Cash is what every bought listing costs; `remaining` is what is still uncovered.
        (decimal Cash, int Remaining, int Used, bool[] UsedSet) Evaluate(bool[] allowed, int? cap)
        {
            var usedSet = new bool[worldCount];
            var used = 0;
            var remaining = quantity;
            decimal cash = 0;
            for (var index = 0; index < listings.Count && remaining > 0; index++)
            {
                var world = worldOf[index];
                if (!allowed[world] || !usedSet[world] && cap is { } stops && used >= stops)
                {
                    continue;
                }

                if (!usedSet[world])
                {
                    usedSet[world] = true;
                    used++;
                }
                cash += listings[index].QuantityAvailable * listings[index].PricePerUnit;
                remaining -= Math.Min(remaining, listings[index].QuantityAvailable);
            }
            return (cash, remaining, used, usedSet);
        }

        var best = new (decimal Cash, bool[] Worlds)?[limit + 1];
        void Consider((decimal Cash, int Remaining, int Used, bool[] UsedSet) result)
        {
            if (result.Remaining <= 0 && result.Used is >= 2 && result.Used <= limit &&
                (best[result.Used] is not { } current || result.Cash < current.Cash))
            {
                best[result.Used] = (result.Cash, result.UsedSet);
            }
        }

        var everyWorld = Enumerable.Repeat(true, worldCount).ToArray();
        var uncapped = Evaluate(everyWorld, cap: null);
        if (uncapped.Remaining > 0)
        {
            return [];
        }

        // 1. The walk capped at k worlds; past the uncapped walk's world count it no longer changes.
        for (var cap = 2; cap <= Math.Min(limit, uncapped.Used); cap++)
        {
            Consider(Evaluate(everyWorld, cap));
        }

        // 2. Backward elimination from the uncapped walk's worlds.
        var kept = (bool[])uncapped.UsedSet.Clone();
        Consider(uncapped);
        while (kept.Count(value => value) > 2)
        {
            (decimal Cash, int Remaining, int Used, bool[] UsedSet)? cheapestDrop = null;
            for (var world = 0; world < worldCount; world++)
            {
                if (!kept[world])
                {
                    continue;
                }

                kept[world] = false;
                var result = Evaluate(kept, cap: null);
                kept[world] = true;
                if (result.Remaining <= 0 && (cheapestDrop is not { } drop || result.Cash < drop.Cash))
                {
                    cheapestDrop = result;
                }
            }

            if (cheapestDrop is not { } next)
            {
                break;
            }
            Consider(next);
            kept = next.UsedSet;
        }

        // 3. Forward selection: uncovered units are charged above the dearest listing, so each step
        // adds the world that covers most for least until the split covers, then keeps adding
        // the world that lowers its cost most.
        var penalty = listings.Max(listing => listing.PricePerUnit) + 1;
        var chosen = new bool[worldCount];
        var bestScore = quantity * penalty;
        for (var step = 0; step < limit; step++)
        {
            (int World, decimal Score, (decimal Cash, int Remaining, int Used, bool[] UsedSet) Result)? pick = null;
            for (var world = 0; world < worldCount; world++)
            {
                if (chosen[world])
                {
                    continue;
                }

                chosen[world] = true;
                var result = Evaluate(chosen, cap: null);
                chosen[world] = false;
                var score = result.Cash + result.Remaining * penalty;
                if (pick is not { } current || score < current.Score)
                {
                    pick = (world, score, result);
                }
            }

            if (pick is not { } add || add.Score >= bestScore)
            {
                break;
            }
            chosen[add.World] = true;
            bestScore = add.Score;
            Consider(add.Result);
        }

        var options = new List<MarketCoverageOption>();
        var cheapestSoFar = decimal.MaxValue;
        for (var count = 2; count <= limit; count++)
        {
            if (best[count] is not { } entry || entry.Cash >= cheapestSoFar)
            {
                continue;
            }

            cheapestSoFar = entry.Cash;
            var selected = Walk(
                listings.Where((_, index) => entry.Worlds[worldOf[index]]).ToList(),
                quantity,
                maxWorlds: null,
                out _);
            var tier = count <= WideWorldCap ? MarketCoverageTier.WideSplit : MarketCoverageTier.CheapestObserved;
            options.Add(CreateOption(plan, tier, qualityPolicy, isDefaultEligible: false, selected));
        }
        return options;
    }

    /// <summary>
    /// Buys the plan's quantity from listings priced strictly below <paramref name="priceCeiling"/>
    /// on at most <paramref name="maxWorlds"/> worlds, whole listings cheapest first, leaving the
    /// rest to a source priced at the ceiling (an NPC vendor, or commissioning the units). The
    /// worlds are chosen to minimize the listings' cost plus the rest at the ceiling, where each
    /// world's units cost <see cref="CostOfUnitsUsed"/>. An exact choice of worlds is
    /// combinatorial, so two heuristics run and the cheaper wins: forward selection, which adds
    /// the world that lowers that total most until no world helps or the limit is reached, and
    /// the cheapest-listings-first walk over every world that <see cref="BuildBoundedSplit"/> uses.
    /// With one world allowed, forward selection is exact. Each world set either heuristic reaches
    /// is a candidate, and <paramref name="travelTolerance"/> chooses among them as it chooses
    /// routes: the cheapest total sets the bar, and the set with the fewest worlds within the
    /// tolerance's premium of it wins (position 11, no premium, is simply the cheapest; position 0
    /// is the fewest worlds). Null when no listing is below the ceiling.
    /// </summary>
    public static MarketCoverageFill? BuildCappedFill(
        DetailedShoppingPlan plan,
        int maxWorlds,
        decimal priceCeiling,
        int travelTolerance,
        MarketCoverageQualityPolicy qualityPolicy = MarketCoverageQualityPolicy.NqOrHq)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var quantity = plan.QuantityNeeded;
        if (quantity <= 0 || maxWorlds < 1 || priceCeiling <= 0)
        {
            return null;
        }

        var ordered = EnumerateMarketListings(plan, qualityPolicy)
            .Where(listing => listing.PricePerUnit < priceCeiling)
            .ToList();
        if (ordered.Count == 0)
        {
            return null;
        }

        // Exactly how the fill is priced: each world's units used at that world's bought-listing
        // average, plus the rest at the ceiling.
        decimal Total(List<MarketCoverageListing> selected)
        {
            var covered = 0;
            decimal cost = 0;
            foreach (var world in ToWorlds(selected))
            {
                covered += world.QuantityCovered;
                cost += CostOfUnitsUsed(world.QuantityCovered, world.QuantityToPurchase, world.CashOutCost);
            }
            return cost + (quantity - covered) * priceCeiling;
        }

        // Each world's listings keep the global cheapest-first order.
        var worlds = ordered
            .GroupBy(listing => (listing.DataCenter, listing.WorldName))
            .Select(group => group.ToList())
            .ToList();
        var chosen = new List<MarketCoverageListing>();
        var used = new bool[worlds.Count];
        var bestTotal = quantity * priceCeiling;
        // Every set that lowers the total, in the order reached; the walk comes last.
        var candidates = new List<(List<MarketCoverageListing> Selected, decimal Total)>();
        for (var step = 0; step < maxWorlds; step++)
        {
            (int World, List<MarketCoverageListing> Merged, List<MarketCoverageListing> Selected, decimal Total)? next = null;
            for (var index = 0; index < worlds.Count; index++)
            {
                if (used[index])
                {
                    continue;
                }

                var merged = Merge(chosen, worlds[index]);
                var selected = Walk(merged, quantity, maxWorlds: null, out _);
                var total = Total(selected);
                if (next == null || total < next.Value.Total)
                {
                    next = (index, merged, selected, total);
                }
            }

            if (next is not { } add || add.Total >= bestTotal)
            {
                break;
            }

            used[add.World] = true;
            chosen = add.Merged;
            bestTotal = add.Total;
            candidates.Add((add.Selected, add.Total));
        }

        var walked = Walk(ordered, quantity, maxWorlds, out _);
        var walkedTotal = Total(walked);
        if (walked.Count > 0 && walkedTotal < quantity * priceCeiling)
        {
            candidates.Add((walked, walkedTotal));
        }

        if (candidates.Count == 0)
        {
            return null;
        }

        // Forward totals only fall, so with no premium allowed the order below keeps the last
        // forward set unless the walk is strictly cheaper.
        var premiumRate = MarketRouteScoring.GetMaximumPremiumRate(travelTolerance);
        var cheapest = candidates.Min(candidate => candidate.Total);
        var best = candidates
            .Select((candidate, index) => (candidate.Selected, candidate.Total, Index: index,
                Worlds: candidate.Selected.Select(listing => (listing.DataCenter, listing.WorldName)).Distinct().Count()))
            .Where(candidate => MarketRouteScoring.IsWithinPremium(candidate.Total, cheapest, premiumRate))
            .OrderBy(candidate => premiumRate == 0m ? 0 : candidate.Worlds)
            .ThenBy(candidate => candidate.Total)
            .ThenBy(candidate => candidate.Index)
            .First()
            .Selected;

        var coverageWorlds = ToWorlds(best);
        return new MarketCoverageFill(
            quantity,
            coverageWorlds.Sum(world => world.QuantityCovered),
            coverageWorlds.Sum(world => world.QuantityToPurchase),
            coverageWorlds.Sum(world => world.CashOutCost),
            coverageWorlds);
    }

    /// <summary>
    /// What the units used from one world cost when each unit is charged its bought listings'
    /// average price: units used × (cash for every unit bought ÷ units bought). Costing per unit
    /// keeps a 999-stack bought for five units from costing as if it were five units' worth.
    /// </summary>
    public static decimal CostOfUnitsUsed(int used, int purchased, decimal cash) =>
        purchased > 0 ? used * cash / purchased : cash;

    private static List<MarketCoverageWorld> ToWorlds(IEnumerable<MarketCoverageListing> listings) => listings
        .GroupBy(listing => (listing.DataCenter, listing.WorldName))
        .Select(group => new MarketCoverageWorld(
            group.Key.DataCenter,
            group.Key.WorldName,
            group.Sum(listing => listing.QuantityUsed),
            group.Sum(listing => listing.QuantityPurchased),
            group.Sum(listing => listing.QuantityUsed * listing.PricePerUnit),
            group.Sum(listing => listing.QuantityPurchased * listing.PricePerUnit)))
        .ToList();

    /// <summary>Two cheapest-first listing sequences as one, in the same order as <see cref="EnumerateMarketListings"/>.</summary>
    private static List<MarketCoverageListing> Merge(List<MarketCoverageListing> left, List<MarketCoverageListing> right)
    {
        var merged = new List<MarketCoverageListing>(left.Count + right.Count);
        int i = 0, j = 0;
        while (i < left.Count || j < right.Count)
        {
            if (j >= right.Count || i < left.Count && CompareListings(left[i], right[j]) <= 0)
            {
                merged.Add(left[i++]);
            }
            else
            {
                merged.Add(right[j++]);
            }
        }
        return merged;
    }

    private static int CompareListings(MarketCoverageListing left, MarketCoverageListing right)
    {
        var comparison = left.PricePerUnit.CompareTo(right.PricePerUnit);
        if (comparison != 0)
        {
            return comparison;
        }
        comparison = right.QuantityAvailable.CompareTo(left.QuantityAvailable);
        if (comparison != 0)
        {
            return comparison;
        }
        comparison = Comparer<string>.Default.Compare(left.DataCenter, right.DataCenter);
        return comparison != 0 ? comparison : Comparer<string>.Default.Compare(left.WorldName, right.WorldName);
    }

    private static IEnumerable<MarketCoverageOption> BuildSingleWorldCandidates(
        DetailedShoppingPlan plan,
        MarketCoverageQualityPolicy qualityPolicy)
    {
        foreach (var world in plan.WorldOptions.Where(IsMarketWorld))
        {
            if (!TryCoverFromListings(world, plan.QuantityNeeded, qualityPolicy, out var listings))
            {
                continue;
            }

            yield return CreateOption(
                plan,
                MarketCoverageTier.SingleWorld,
                qualityPolicy,
                isDefaultEligible: true,
                listings);
        }
    }

    private static IEnumerable<MarketCoverageOption> BuildSplitCandidates(
        DetailedShoppingPlan plan,
        MarketCoverageQualityPolicy qualityPolicy,
        IReadOnlyList<MarketCoverageListing> orderedListings)
    {
        if (TryCoverAcrossWorlds(
                plan,
                qualityPolicy,
                maxWorlds: DefaultCompactWorldCap,
                orderedListings,
                out var compactListings))
        {
            var compact = CreateOption(
                plan,
                MarketCoverageTier.CompactSplit,
                qualityPolicy,
                isDefaultEligible: true,
                compactListings);
            if (IsMeaningfulSplit(compact, plan.QuantityNeeded, DefaultCompactWorldCap))
            {
                yield return compact;
            }
        }

        if (TryCoverAcrossWorlds(
                plan,
                qualityPolicy,
                maxWorlds: WideWorldCap,
                orderedListings,
                out var wideListings))
        {
            var wide = CreateOption(
                plan,
                MarketCoverageTier.WideSplit,
                qualityPolicy,
                isDefaultEligible: false,
                wideListings);
            if (wide.Friction.WorldCount > 1)
            {
                yield return wide;
            }
        }

        if (TryCoverAcrossWorlds(
                plan,
                qualityPolicy,
                maxWorlds: null,
                orderedListings,
                out var cheapestListings))
        {
            var cheapest = CreateOption(
                plan,
                MarketCoverageTier.CheapestObserved,
                qualityPolicy,
                isDefaultEligible: false,
                cheapestListings);
            if (cheapest.Friction.WorldCount > 1)
            {
                yield return cheapest;
            }
        }
    }

    private static bool TryCoverFromListings(
        WorldShoppingSummary world,
        int quantityNeeded,
        MarketCoverageQualityPolicy qualityPolicy,
        out List<MarketCoverageListing> selectedListings)
    {
        selectedListings = [];
        var remaining = quantityNeeded;
        var eligibleListings = world.Listings
            .Where(listing => listing.Quantity > 0 && listing.PricePerUnit > 0)
            .Where(listing => qualityPolicy != MarketCoverageQualityPolicy.HqOnly || listing.IsHq)
            .ToList();
        if (!IsPriceOrdered(eligibleListings))
        {
            eligibleListings = eligibleListings
                .OrderBy(listing => listing.PricePerUnit)
                .ToList();
        }

        foreach (var listing in eligibleListings)
        {
            var used = Math.Min(remaining, listing.Quantity);
            selectedListings.Add(new MarketCoverageListing(
                world.DataCenter,
                world.WorldName,
                listing.Quantity,
                used,
                listing.Quantity,
                listing.PricePerUnit,
                listing.IsHq));
            remaining -= used;
            if (remaining <= 0)
            {
                return true;
            }
        }

        selectedListings.Clear();
        return false;
    }

    private static bool TryCoverAcrossWorlds(
        DetailedShoppingPlan plan,
        MarketCoverageQualityPolicy qualityPolicy,
        int? maxWorlds,
        IReadOnlyList<MarketCoverageListing> orderedListings,
        out List<MarketCoverageListing> selectedListings)
    {
        selectedListings = Walk(orderedListings, plan.QuantityNeeded, maxWorlds, out var remaining);
        if (remaining <= 0)
        {
            return true;
        }

        selectedListings.Clear();
        return false;
    }

    /// <summary>
    /// Whole listings in the given order until <paramref name="quantity"/> is covered, skipping
    /// listings on a new world once <paramref name="maxWorlds"/> worlds are in use; what is still
    /// needed when the listings run out is returned in <paramref name="remaining"/>.
    /// </summary>
    private static List<MarketCoverageListing> Walk(
        IReadOnlyList<MarketCoverageListing> orderedListings,
        int quantity,
        int? maxWorlds,
        out int remaining)
    {
        var selectedListings = new List<MarketCoverageListing>();
        remaining = quantity;
        var selectedWorlds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var listing in orderedListings)
        {
            var worldKey = $"{listing.DataCenter}|{listing.WorldName}";
            if (!selectedWorlds.Contains(worldKey) &&
                maxWorlds.HasValue &&
                selectedWorlds.Count >= maxWorlds.Value)
            {
                continue;
            }

            var used = Math.Min(remaining, listing.QuantityAvailable);
            selectedListings.Add(listing with
            {
                QuantityUsed = used,
                QuantityPurchased = listing.QuantityAvailable
            });
            selectedWorlds.Add(worldKey);
            remaining -= used;
            if (remaining <= 0)
            {
                break;
            }
        }

        return selectedListings;
    }

    private static List<MarketCoverageListing> EnumerateMarketListings(
        DetailedShoppingPlan plan,
        MarketCoverageQualityPolicy qualityPolicy)
    {
        var sources = plan.WorldOptions
            .Where(IsMarketWorld)
            .Select(world => world.Listings
                .Where(listing => listing.Quantity > 0 && listing.PricePerUnit > 0)
                .Where(listing => qualityPolicy != MarketCoverageQualityPolicy.HqOnly || listing.IsHq)
                .Select(listing => new MarketCoverageListing(
                    world.DataCenter,
                    world.WorldName,
                    listing.Quantity,
                    QuantityUsed: 0,
                    QuantityPurchased: 0,
                    listing.PricePerUnit,
                    listing.IsHq))
                .ToList())
            .Where(source => source.Count > 0)
            .ToList();
        for (var index = 0; index < sources.Count; index++)
        {
            if (!IsCoverageOrdered(sources[index]))
            {
                sources[index] = sources[index]
                    .OrderBy(listing => listing.PricePerUnit)
                    .ThenByDescending(listing => listing.QuantityAvailable)
                    .ToList();
            }
        }

        var queue = new PriorityQueue<CoverageCursor, CoveragePriority>(CoveragePriorityComparer.Instance);
        for (var sourceIndex = 0; sourceIndex < sources.Count; sourceIndex++)
        {
            Enqueue(sourceIndex, listingIndex: 0);
        }

        var ordered = new List<MarketCoverageListing>(sources.Sum(source => source.Count));
        while (queue.TryDequeue(out var cursor, out _))
        {
            ordered.Add(cursor.Listing);
            Enqueue(cursor.SourceIndex, cursor.ListingIndex + 1);
        }
        return ordered;

        void Enqueue(int sourceIndex, int listingIndex)
        {
            if (listingIndex >= sources[sourceIndex].Count)
            {
                return;
            }
            var listing = sources[sourceIndex][listingIndex];
            queue.Enqueue(
                new CoverageCursor(listing, sourceIndex, listingIndex),
                new CoveragePriority(
                    listing.PricePerUnit,
                    listing.QuantityAvailable,
                    listing.DataCenter,
                    listing.WorldName,
                    sourceIndex,
                    listingIndex));
        }
    }

    private static bool IsPriceOrdered(IReadOnlyList<ShoppingListingEntry> listings)
    {
        for (var index = 1; index < listings.Count; index++)
        {
            if (listings[index - 1].PricePerUnit > listings[index].PricePerUnit)
            {
                return false;
            }
        }
        return true;
    }

    private static bool IsCoverageOrdered(IReadOnlyList<MarketCoverageListing> listings)
    {
        for (var index = 1; index < listings.Count; index++)
        {
            var previous = listings[index - 1];
            var current = listings[index];
            if (previous.PricePerUnit > current.PricePerUnit ||
                previous.PricePerUnit == current.PricePerUnit &&
                previous.QuantityAvailable < current.QuantityAvailable)
            {
                return false;
            }
        }
        return true;
    }

    private static bool IsMeaningfulSplit(
        MarketCoverageOption option,
        int quantityNeeded,
        int maxWorlds)
    {
        if (option.Worlds.Count < 2 || option.Worlds.Count > maxWorlds)
        {
            return false;
        }

        var supplementalFloor = GetMinimumSupplementalContribution(quantityNeeded);
        return option.Worlds
            .OrderByDescending(world => world.QuantityCovered)
            .Skip(1)
            .All(world => world.QuantityCovered >= supplementalFloor);
    }

    private static int GetMinimumSupplementalContribution(int quantityNeeded)
    {
        return Math.Min(
            quantityNeeded,
            Math.Max(MinimumSupplementalQuantity, (int)Math.Ceiling(quantityNeeded * MinimumSupplementalRatio)));
    }

    private static MarketCoverageOption CreateOption(
        DetailedShoppingPlan plan,
        MarketCoverageTier tier,
        MarketCoverageQualityPolicy qualityPolicy,
        bool isDefaultEligible,
        IReadOnlyList<MarketCoverageListing> listings)
    {
        var worlds = listings
            .GroupBy(listing => new { listing.DataCenter, listing.WorldName })
            .Select(group => new MarketCoverageWorld(
                group.Key.DataCenter,
                group.Key.WorldName,
                group.Sum(listing => listing.QuantityUsed),
                group.Sum(listing => listing.QuantityPurchased),
                group.Sum(listing => listing.QuantityUsed * listing.PricePerUnit),
                group.Sum(listing => listing.QuantityPurchased * listing.PricePerUnit)))
            .OrderBy(world => world.DataCenter)
            .ThenBy(world => world.WorldName)
            .ToList();

        var quantityToPurchase = worlds.Sum(world => world.QuantityToPurchase);
        var exactNeededCost = worlds.Sum(world => world.ExactNeededCost);
        var cashOutCost = worlds.Sum(world => world.CashOutCost);
        var candidateId = string.Join(
            "-",
            plan.ItemId,
            plan.QuantityNeeded,
            tier.ToString().ToLowerInvariant(),
            qualityPolicy.ToString().ToLowerInvariant(),
            string.Join("_", worlds.Select(world => $"{world.DataCenter}.{world.WorldName}")));

        return new MarketCoverageOption(
            candidateId,
            tier,
            MarketCoverageKind.SupportedListings,
            qualityPolicy,
            plan.QuantityNeeded,
            quantityToPurchase,
            Math.Max(0, quantityToPurchase - plan.QuantityNeeded),
            exactNeededCost,
            cashOutCost,
            plan.QuantityNeeded > 0 ? exactNeededCost / plan.QuantityNeeded : 0,
            MarketCoveragePriceBand.Unknown,
            worlds,
            listings,
            new MarketCoverageFriction(
                worlds.Count,
                worlds.Select(world => world.DataCenter).Distinct(StringComparer.OrdinalIgnoreCase).Count(),
                worlds.Count == 0 ? 0 : worlds.Min(world => world.QuantityCovered),
                worlds.Count == 0 ? 0 : worlds.Max(world => world.QuantityCovered),
                Math.Max(0, quantityToPurchase - plan.QuantityNeeded)),
            MarketCoverageSavings.None,
            isDefaultEligible,
            DegradedReason: null);
    }

    private static bool IsMarketWorld(WorldShoppingSummary world)
    {
        return !string.Equals(
            world.WorldName,
            MarketShoppingConstants.VendorWorldName,
            StringComparison.OrdinalIgnoreCase);
    }

    private readonly record struct CoverageCursor(
        MarketCoverageListing Listing,
        int SourceIndex,
        int ListingIndex);

    private readonly record struct CoveragePriority(
        decimal PricePerUnit,
        int QuantityAvailable,
        string DataCenter,
        string WorldName,
        int SourceIndex,
        int ListingIndex);

    private sealed class CoveragePriorityComparer : IComparer<CoveragePriority>
    {
        public static CoveragePriorityComparer Instance { get; } = new();

        public int Compare(CoveragePriority left, CoveragePriority right)
        {
            var comparison = left.PricePerUnit.CompareTo(right.PricePerUnit);
            if (comparison != 0)
            {
                return comparison;
            }
            comparison = right.QuantityAvailable.CompareTo(left.QuantityAvailable);
            if (comparison != 0)
            {
                return comparison;
            }
            comparison = Comparer<string>.Default.Compare(left.DataCenter, right.DataCenter);
            if (comparison != 0)
            {
                return comparison;
            }
            comparison = Comparer<string>.Default.Compare(left.WorldName, right.WorldName);
            if (comparison != 0)
            {
                return comparison;
            }
            comparison = left.SourceIndex.CompareTo(right.SourceIndex);
            return comparison != 0 ? comparison : left.ListingIndex.CompareTo(right.ListingIndex);
        }
    }
}
