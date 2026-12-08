using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace HuiYi.Tests;

public class DesktopFontSizeTests
{
    [Fact]
    public void Desktop_text_uses_the_shared_type_scale()
    {
        var root = DesktopSource();
        var errors = new List<string>();
        var xamlExceptions = XamlExceptions.ToHashSet();
        var codeExceptions = CodeExceptions.ToHashSet();
        foreach (var path in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).Order())
        {
            var file = Path.GetRelativePath(root, path).Replace('\\', '/');
            if (file.Split('/').Any(segment => segment is "obj" or "bin")) continue;
            if (path.EndsWith(".xaml", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var element in XDocument.Load(path, LoadOptions.SetLineInfo).Descendants())
                {
                    foreach (var attribute in element.Attributes().Where(a => IsFontSize(a.Name.LocalName)))
                        Check(attribute.Value, element, attribute);
                    if (element.Name.LocalName == "Setter" && IsFontSize((string?)element.Attribute("Property") ?? ""))
                        Check((string?)element.Attribute("Value") ?? element.Element(element.Name.Namespace + "Setter.Value")?.Value ?? "", element, element);
                    if (IsFontSize(element.Name.LocalName)) Check(element.Value, element, element);
                }
            }
            else if (path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
            {
                var source = File.ReadAllText(path);
                var lines = source.ReplaceLineEndings("\n").Split('\n');
                foreach (Match match in NumericAssignments(source))
                {
                    var line = source.AsSpan(0, match.Index).Count('\n');
                    var current = lines[line].Trim();
                    var previous = line > 0 ? lines[line - 1].Trim() : "";
                    var hasGlyph = file switch
                    {
                        "MainWindow.xaml.cs" or "MeetingPromptWindow.cs" when previous.StartsWith("Style =", StringComparison.Ordinal) => line >= 2 && lines[line - 2].Trim() == "Content = \"×\",",
                        _ => (previous + current).Contains("Icons", StringComparison.Ordinal) || (previous + current).Contains("Glyph", StringComparison.Ordinal)
                            || (previous + current).Any(c => "●!✎✓•".Contains(c)),
                    };
                    if (!hasGlyph || !codeExceptions.Remove((file, previous, current)))
                        errors.Add($"{file}:{line + 1}: {match.Value.Trim()}");
                }
            }

            void Check(string value, XElement element, IXmlLineInfo location)
            {
                if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out _)) return;
                var identity = (string?)element.Attribute("Text") ?? (string?)element.Attribute("Content")
                    ?? (string?)element.Attribute(XName.Get("Name", "http://schemas.microsoft.com/winfx/2006/xaml")) ?? "";
                var display = file == "SubtitleWindow.xaml" && identity is "TranslationText" or "SourceText";
                if (!(display || IsIconGlyph(identity, (string?)element.Attribute("FontFamily"))) || !xamlExceptions.Remove((file, element.Name.LocalName, identity, value)))
                    errors.Add($"{file}:{location.LineNumber}: FontSize={value}");
            }
        }

        errors.AddRange(xamlExceptions.Select(x => $"Remove stale XAML exception: {x}"));
        errors.AddRange(codeExceptions.Select(x => $"Remove stale C# exception: {x}"));
        Assert.True(errors.Count == 0, "Use DesktopType for user-readable desktop text:\n" + string.Join("\n", errors));
    }

    private static bool IsFontSize(string name) => name.Split('.').Last() == "FontSize";

    private static string DesktopSource([CallerFilePath] string testFile = "")
    {
        for (var dir = new DirectoryInfo(Path.GetDirectoryName(testFile)!); dir != null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "HuiYi.sln"))) return Path.Combine(dir.FullName, "src", "HuiYi");
        throw new DirectoryNotFoundException($"Cannot locate HuiYi.sln from {testFile}");
    }

    // Existing fractional sizes for icons are optical corrections; do not use them for text.
    // Dialog uses DesktopType × interface scale; NotesWindow uses a separate ReadingTransform.
    // SubtitleWindow.RefreshSize sets both streams from Display, not from the interface scale.
    private static readonly Regex FontExpression = new(
        @"(?:\b(?:FontSize|fontSize)\s*=(?!=)|\b(?:SetValue|Setter)\s*\(\s*(?:\w+\.)*FontSizeProperty\s*,)\s*(?<value>[^,;{}\r\n]+)");
    private static readonly Regex NumericLiteral = new(@"(?<![\w.])(?:0[xX][0-9a-fA-F_]+|[0-9][0-9_]*(?:\.[0-9_]*)?|\.[0-9_]+)(?:[eE][+-]?[0-9_]+)?[fFdDmM]?(?!\w)");
    private static IEnumerable<Match> NumericAssignments(string source) => FontExpression.Matches(source).Cast<Match>()
        .Where(m => NumericLiteral.IsMatch(m.Groups["value"].Value));

    [Theory]
    [InlineData("SetValue(TextBlock.FontSizeProperty, 14d)")]
    [InlineData("new Setter(Control.FontSizeProperty, 14d)")]
    [InlineData("FontSize = scale * 14")]
    [InlineData("FontSize = (double)14")]
    public void DetectsBareSizesInAlternateSyntax(string code) => Assert.Single(NumericAssignments(code));

    private static bool IsIconGlyph(string text, string? font) => text == "{Binding StarGlyph}"
        || text.Length == 1 && ("⌕＋›⋯✎▶▾".Contains(text[0])
            || text[0] is >= '' and <= '' && font?.Contains("Segoe", StringComparison.Ordinal) == true
                && (font.Contains("Icons", StringComparison.Ordinal) || font.Contains("MDL2", StringComparison.Ordinal)));

    private static readonly (string File, string Element, string Identity, string Value)[] XamlExceptions =
    [
        ("App.xaml", "TextBlock", "", "10"),
        ("App.xaml", "TextBlock", "", "12"),
        ("App.xaml", "TextBlock", "", "12"),
        ("MainWindow.xaml", "TextBlock", "", "14.5"),
        ("MainWindow.xaml", "TextBlock", "", "14.5"),
        ("MainWindow.xaml", "TextBlock", "", "14.5"),
        ("MainWindow.xaml", "TextBlock", "", "14.5"),
        ("MainWindow.xaml", "TextBlock", "⌕", "14"),
        ("MainWindow.xaml", "Button", "＋", "17"),
        ("MainWindow.xaml", "TextBlock", "", "17"),
        ("MainWindow.xaml", "TextBlock", "›", "17"),
        ("MainWindow.xaml", "Button", "⋯", "17"),
        ("MainWindow.xaml", "TextBlock", "", "13"),
        ("MainWindow.xaml", "TextBlock", "", "12"),
        ("MainWindow.xaml", "TextBlock", "✎", "11.5"),
        ("MainWindow.xaml", "TextBlock", "", "11"),
        ("MainWindow.xaml", "Button", "▶", "12"),
        ("MainWindow.xaml", "TextBlock", "▾", "10"),
        ("MainWindow.xaml", "TextBlock", "▶", "9"),
        ("MainWindow.xaml", "TextBlock", "{Binding StarGlyph}", "12"),
        ("MainWindow.xaml", "TextBlock", "✎", "13"),
        ("NotesWindow.xaml", "TextBlock", "", "11"),
        ("NotesWindow.xaml", "TextBlock", "", "14"),
        ("NotesWindow.xaml", "TextBlock", "", "13"),
        ("NotesWindow.xaml", "TextBlock", "", "14"),
        ("NotesWindow.xaml", "TextBlock", "", "13"),
        ("NotesWindow.xaml", "TextBlock", "", "13"),
        ("NotesWindow.xaml", "TextBlock", "✎", "10"),
        ("NotesWindow.xaml", "TextBlock", "{Binding StarGlyph}", "12"),
        ("NotesWindow.xaml", "TextBlock", "", "24"),
        ("SubtitleWindow.xaml", "TextBlock", "", "13"),
        ("SubtitleWindow.xaml", "TextBlock", "", "12"),
        ("SubtitleWindow.xaml", "TextBlock", "", "12.5"),
        ("SubtitleWindow.xaml", "TextBlock", "", "13"),
        ("SubtitleWindow.xaml", "TextBlock", "", "12"),
        // Display design-time defaults, replaced by RefreshSize when the subtitle opens.
        ("SubtitleWindow.xaml", "TextBlock", "TranslationText", "26"),
        ("SubtitleWindow.xaml", "TextBlock", "SourceText", "15"),
    ];

    private static readonly (string File, string PreviousLine, string Line)[] CodeExceptions =
    [
        ("AskMeetingWindow.cs", "Text = iconGlyph,", "FontSize = 12,"),
        ("Dialog.cs", "Text = danger ? \"\" : \"\", FontFamily = new FontFamily(\"Segoe Fluent Icons, Segoe MDL2 Assets\"),", "FontSize = 18, Foreground = new SolidColorBrush(accent),"),
        ("MainWindow.xaml.cs", "Style = (Style)FindResource(\"GhostBtn\"),", "FontSize = 12,"),
        ("MediaImportWindow.cs", "{", "Text = \"\\uE8B5\", FontFamily = new System.Windows.Media.FontFamily(\"Segoe Fluent Icons, Segoe MDL2 Assets\"), FontSize = 28,"),
        ("MeetingPromptWindow.cs", "Style = (Style)Application.Current.FindResource(\"GhostBtn\"),", "FontSize = 14,"),
        ("MeetingPromptWindow.cs", "Text = \"●\",", "FontSize = 14,"),
        ("NotesRenderer.cs", "{", "Text = \"!\", Foreground = Brushes.White, FontSize = 11, FontWeight = FontWeights.Bold,"),
        ("ScratchpadWindow.cs", "Text = \"✎\",", "FontSize = 15,"),
        ("TodoCenterWindow.cs", "Text = \"✓\",", "FontSize = 17,"),
        ("UpdateWindow.cs", "Style = (Style)Application.Current.FindResource(\"GhostBtn\"), Padding = new Thickness(6, 2, 6, 2), ToolTip = L.T(\"下次提醒\"),", "Content = new TextBlock { Text = \"\", FontFamily = new FontFamily(\"Segoe Fluent Icons, Segoe MDL2 Assets\"), FontSize = 12, Foreground = grey },"),
        ("UpdateWindow.cs", "var row = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };", "var dot = new TextBlock { Text = \"•\", Foreground = Theme.Primary, FontSize = 13, Margin = new Thickness(0, 0, 8, 0) };"),
        ("VoiceLibraryWindow.cs", "FontFamily = new FontFamily(\"Segoe Fluent Icons, Segoe MDL2 Assets\"),", "FontSize = 16,"),
    ];
}
