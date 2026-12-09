namespace Kameo.Core
{
    /// <summary>How the desktop orders a harness's profile cards by plan usage.</summary>
    public enum ProfileSortOrder
    {
        /// <summary>Lowest usage at the tightest limit first.</summary>
        UtilizationAscending,
        /// <summary>Highest usage at the tightest limit first.</summary>
        UtilizationDescending,
        /// <summary>The tightest limit that resets soonest first.</summary>
        ResetAscending,
        /// <summary>The tightest limit that resets latest first.</summary>
        ResetDescending
    }
}
