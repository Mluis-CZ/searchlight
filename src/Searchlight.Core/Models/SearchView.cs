namespace Searchlight.Core.Models;

/// <summary>What the result list shows: a normal search, or one of the browse views.</summary>
public enum SearchView
{
    Normal,

    /// <summary>Files by date modified, newest first (as of the last sync).</summary>
    RecentlyChanged,

    /// <summary>Files whose name and size match another file in scope, biggest waste first.</summary>
    Duplicates
}
