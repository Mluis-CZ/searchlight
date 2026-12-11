namespace Searchlight.Core.Models;

/// <summary>
/// Multi-selectable file-type filter flags from the Windows 11 Companion Side Panel.
/// Multiple flags can be combined (e.g. Photos | CadDrawings | ThreeDModels | Pdf).
/// When All (0) is set, all file types and folders are included.
/// </summary>
[Flags]
public enum SearchFileTypeFilter
{
    All = 0,
    FoldersOnly = 1 << 0,
    Pdf = 1 << 1,
    CadDrawings = 1 << 2,
    ThreeDModels = 1 << 3,
    Photos = 1 << 4,
    Office = 1 << 5
}
