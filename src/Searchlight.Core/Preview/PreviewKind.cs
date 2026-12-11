namespace Searchlight.Core.Preview;

/// <summary>Which viewer the preview window uses for a file.</summary>
public enum PreviewKind
{
    /// <summary>No rich viewer: large shell thumbnail + metadata.</summary>
    None,
    Model3D,
    Cad2D,
    Pdf,
    Image,
    Video,
    Audio,
    Text,
    /// <summary>Word/Excel/PowerPoint/Outlook…: the Windows preview handler, else an offline web conversion.</summary>
    Office,
}
