using Searchlight.Core.Services;

namespace Searchlight.Tests;

public sealed class Phase6WindowsIntegrationTests
{
    [Fact]
    public void WindowsStartupService_BuildsQuotedBackgroundStartupCommand()
    {
        var command = WindowsStartupService.BuildStartupCommandValue(@"C:\Program Files\Searchlight\Searchlight.App.exe");
        Assert.Equal("\"C:\\Program Files\\Searchlight\\Searchlight.App.exe\" --background", command);
    }

    [Fact]
    public void ExplorerService_PreservesUncPathsWithSpacesAndSpecialCharacters_WithoutMappedDrives()
    {
        var uncFolder = @"\\server\company\PHOTOS\004.0247.00154B4-383 Rozdíl barvy";
        var uncFile = @"\\server\company\SALES\CAD\PUBLIC\DRAWINGS\006.0000.00231_Rev A.dwg";

        var folderArgs = ExplorerService.BuildExplorerArguments(uncFolder, isDirectory: true);
        var fileArgs = ExplorerService.BuildExplorerArguments(uncFile, isDirectory: false);

        Assert.Equal($"\"{uncFolder}\"", folderArgs);
        Assert.Equal($"/select,\"{uncFile}\"", fileArgs);
    }
}
