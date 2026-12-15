using System.IO;
using System.Text.RegularExpressions;
using Xunit;

namespace OverTranslate.Tests;

/// <summary>
/// Every style and brush the 詞彙表 card names exists in this fork. The card was ported from upstream
/// (#228), and a resource upstream keeps in its shared styles that this fork lacks is not a build
/// error: the shell window that hosts the card throws while loading, and 設定 does not open at all
/// (2026-12-15, DangerButton).
/// </summary>
public class GlossaryOverlayResourcesTests
{
    [Fact]
    public void EveryResourceTheCardNamesIsDefined()
    {
        var project = StringsParityTests.ProjectDirectory();
        var card = File.ReadAllText(Path.Combine(project, "Views", "Settings", "GlossaryOverlay.xaml"));
        var code = File.ReadAllText(Path.Combine(project, "Views", "Settings", "GlossaryOverlay.xaml.cs"));

        var named = Regex.Matches(card, @"\{(?:Static|Dynamic)Resource\s+([A-Za-z0-9_.]+)\}")
            .Select(match => match.Groups[1].Value)
            .Concat(Regex.Matches(code, @"(?:FindResource|SetResourceReference\([^,]+,)\s*""([A-Za-z0-9_.]+)""")
                .Select(match => match.Groups[1].Value))
            .Distinct()
            .ToList();

        var defined = new[] { "Themes", "Resources" }
            .SelectMany(folder => Directory.GetFiles(Path.Combine(project, folder), "*.xaml"))
            .Append(Path.Combine(project, "App.xaml"))
            .Where(File.Exists)
            .Select(File.ReadAllText)
            .Append(card)
            .ToList();

        var missing = named
            .Where(key => !defined.Any(text => text.Contains($"x:Key=\"{key}\"", StringComparison.Ordinal)))
            .ToList();

        Assert.Empty(missing);
    }
}
