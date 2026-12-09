namespace Kameo.Core
{
    using System;
    using System.Collections.Generic;
    using System.Linq;

    /// <summary>
    /// Orders profiles by plan usage. Profiles with usage come first in the chosen order; profiles without usage, such as
    /// API keys or signed-out logins, follow in their original order. Ties also keep their original order.
    /// </summary>
    public static class ProfileSorting
    {
        /// <summary>The order used when none was chosen for a harness.</summary>
        public const ProfileSortOrder Default = ProfileSortOrder.UtilizationAscending;

        /// <summary>Every order, in the order the desktop lists them.</summary>
        public static IReadOnlyList<ProfileSortOrder> All { get; } = Array.AsReadOnly(new[]
        {
            ProfileSortOrder.UtilizationAscending, ProfileSortOrder.UtilizationDescending, ProfileSortOrder.ResetAscending, ProfileSortOrder.ResetDescending
        });

        /// <summary>The display label of an order, such as "Utilization Ascending".</summary>
        /// <param name="order">The order.</param>
        /// <exception cref="ArgumentOutOfRangeException">The order is not defined.</exception>
        public static string Label(ProfileSortOrder order) => order switch
        {
            ProfileSortOrder.UtilizationAscending => "Utilization Ascending",
            ProfileSortOrder.UtilizationDescending => "Utilization Descending",
            ProfileSortOrder.ResetAscending => "Reset Ascending",
            ProfileSortOrder.ResetDescending => "Reset Descending",
            _ => throw new ArgumentOutOfRangeException(nameof(order))
        };

        /// <summary>The value stored in the preference for an order.</summary>
        /// <param name="order">The order.</param>
        /// <exception cref="ArgumentOutOfRangeException">The order is not defined.</exception>
        public static string Id(ProfileSortOrder order) => order switch
        {
            ProfileSortOrder.UtilizationAscending => "utilization-ascending",
            ProfileSortOrder.UtilizationDescending => "utilization-descending",
            ProfileSortOrder.ResetAscending => "reset-ascending",
            ProfileSortOrder.ResetDescending => "reset-descending",
            _ => throw new ArgumentOutOfRangeException(nameof(order))
        };

        /// <summary>Returns the order a stored value names, or <see cref="Default"/> when it is unknown or null.</summary>
        /// <param name="id">A value from <see cref="Id"/>.</param>
        public static ProfileSortOrder Parse(string? id)
        {
            foreach (ProfileSortOrder order in All)
                if (string.Equals(Id(order), id, StringComparison.Ordinal)) return order;
            return Default;
        }

        /// <summary>The preference name that remembers a harness's sort order.</summary>
        /// <param name="harness">The harness.</param>
        public static string PreferenceName(HarnessKind harness) => "profile-sort-" + HarnessCatalog.Command(harness);

        /// <summary>
        /// The reset time of a report's tightest limit: the window with the highest percentage used among those with a
        /// known reset, the earliest of them on a tie. Null when the report has no usage or no window reports a reset.
        /// </summary>
        /// <param name="report">The usage report.</param>
        public static DateTimeOffset? TightestReset(UsageReport report)
        {
            ArgumentNullException.ThrowIfNull(report);
            if (report.Status != UsageStatus.Available) return null;
            UsageWindow? tightest = null;
            foreach (UsageWindow window in report.Windows)
            {
                if (window.ResetsAt == null) continue;
                if (tightest == null || window.UsedPercent > tightest.UsedPercent
                    || (window.UsedPercent == tightest.UsedPercent && window.ResetsAt < tightest.ResetsAt)) tightest = window;
            }
            return tightest?.ResetsAt;
        }

        /// <summary>Returns the profiles in the chosen order. The input is not changed.</summary>
        /// <param name="profiles">The profiles in their original order.</param>
        /// <param name="usage">Usage reports by profile identifier. Profiles without one sort last.</param>
        /// <param name="order">The order.</param>
        /// <exception cref="ArgumentOutOfRangeException">The order is not defined.</exception>
        public static IReadOnlyList<Profile> Sort(IEnumerable<Profile> profiles, IReadOnlyDictionary<string, UsageReport> usage, ProfileSortOrder order)
        {
            ArgumentNullException.ThrowIfNull(profiles);
            ArgumentNullException.ThrowIfNull(usage);
            if (!All.Contains(order)) throw new ArgumentOutOfRangeException(nameof(order));
            List<Profile> ranked = new List<Profile>();
            List<Profile> unranked = new List<Profile>();
            Dictionary<string, double> keys = new Dictionary<string, double>(StringComparer.Ordinal);
            bool byReset = order is ProfileSortOrder.ResetAscending or ProfileSortOrder.ResetDescending;
            foreach (Profile profile in profiles)
            {
                double? key = null;
                if (usage.TryGetValue(profile.Id, out UsageReport? report) && report.Status == UsageStatus.Available && report.Windows.Count > 0)
                {
                    if (!byReset) key = report.PeakPercent;
                    else if (TightestReset(report) is DateTimeOffset reset) key = reset.UtcTicks;
                }
                if (key == null) unranked.Add(profile);
                else { keys[profile.Id] = key.Value; ranked.Add(profile); }
            }
            IEnumerable<Profile> sorted = order is ProfileSortOrder.UtilizationAscending or ProfileSortOrder.ResetAscending
                ? ranked.OrderBy(profile => keys[profile.Id])
                : ranked.OrderByDescending(profile => keys[profile.Id]);
            return sorted.Concat(unranked).ToList();
        }
    }
}
