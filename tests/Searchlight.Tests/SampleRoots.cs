using System.Runtime.CompilerServices;
using Searchlight.Core.Models;

namespace Searchlight.Tests;

/// <summary>
/// The app ships with no built-in locations; tests that open a fresh database expect two
/// sample network locations (ids 1 and 2), so seed those for the whole test assembly.
/// </summary>
internal static class SampleRoots
{
    [ModuleInitializer]
    internal static void Seed() => SearchRoot.SeedRootsForTests =
    [
        new SearchRoot { Id = 1, Name = "Team Photos", Path = @"\\server\company\PHOTOS", Enabled = true, CreatedUtc = DateTime.UtcNow, Status = SearchRootStatus.Ready },
        new SearchRoot { Id = 2, Name = "CAD Drawings", Path = @"\\server\company\SALES\CAD\PUBLIC\DRAWINGS", Enabled = true, CreatedUtc = DateTime.UtcNow, Status = SearchRootStatus.Ready },
    ];
}
