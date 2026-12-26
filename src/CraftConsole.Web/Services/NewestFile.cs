namespace CraftConsole.Web.Services;

/// <summary>Which file to use when the panel chooses, rather than the user.</summary>
internal static class NewestFile
{
    /// <summary>
    /// The newest release, or the newest file of any kind if there is no release. Someone who
    /// already runs a beta or alpha keeps getting the newest file, since an older release would
    /// be a downgrade. The list must be newest first and not empty.
    /// </summary>
    public static T Pick<T>(IReadOnlyList<T> newestFirst, Func<T, string> channel, Func<T, bool>? isInstalled = null)
        where T : class
    {
        var installed = isInstalled is null ? null : newestFirst.FirstOrDefault(isInstalled);
        if (installed is not null && channel(installed) is ("beta" or "alpha")) return newestFirst[0];
        return newestFirst.FirstOrDefault(f => channel(f) == "release") ?? newestFirst[0];
    }
}
