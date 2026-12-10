using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Platform;

namespace TeletextRecoveReese;

/// <summary>
/// User interface translation (deplo-trr fork). The interface is written in
/// English; when another language is chosen, every text is translated while it
/// is shown: window titles, menus, labels, buttons, tooltips and messages, set in
/// XAML or in code. Values used by the program (combo box items, file names,
/// settings) stay English, so nothing else changes. Translations live in
/// <c>Assets/Localization/&lt;language&gt;.tsv</c>: English text, a tab, the
/// translation; <c>\n</c> for line breaks; <c>{0}</c>, <c>{1}</c>... for the
/// variable parts of a message. Multi-line messages are also translated line
/// by line. The language is read at startup: changing it needs a restart.
/// </summary>
public static class Localization
{
    public const string English = "en";
    public const string Italian = "it";

    private static readonly Dictionary<string, string> Exact = new(StringComparer.Ordinal);
    private static readonly List<(Regex Pattern, string Translation, int Literal)> Templates = new();
    [ThreadStatic] private static bool _applying;

    /// <summary>The language of this run ("en" or "it").</summary>
    public static string Language { get; private set; } = English;

    /// <summary>The language saved in the session file, read before any window is created.</summary>
    public static string ReadSavedLanguage(string sessionStatePath)
    {
        // For tests and side-by-side runs: overrides the saved choice for this process only.
        string? forced = Environment.GetEnvironmentVariable("DEPLO_TRR_LANGUAGE");
        if (forced is English or Italian) return forced;
        try
        {
            if (!File.Exists(sessionStatePath)) return English;
            using var document = JsonDocument.Parse(File.ReadAllText(sessionStatePath));
            return document.RootElement.TryGetProperty("UiLanguage", out var value)
                   && value.ValueKind == JsonValueKind.String
                   && value.GetString() == Italian
                ? Italian
                : English;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return English;
        }
    }

    /// <summary>Load the translation and start translating texts as they are set.
    /// Call before the first window is created.</summary>
    public static void Initialize(string language)
    {
        if (language != Italian) return;
        using (var stream = AssetLoader.Open(new Uri($"avares://TeletextRecoveReese/Assets/Localization/{language}.tsv")))
            Load(stream);
        Language = language;

        Watch<TextBlock>(TextBlock.TextProperty);
        Watch<ContentControl>(ContentControl.ContentProperty);
        Watch<HeaderedContentControl>(HeaderedContentControl.HeaderProperty);
        Watch<MenuItem>(MenuItem.HeaderProperty);
        Watch<Window>(Window.TitleProperty);
        Watch<TextBox>(TextBox.PlaceholderTextProperty);
        Watch<Control>(ToolTip.TipProperty);
        Watch<NativeMenuItem>(NativeMenuItem.HeaderProperty);
    }

    /// <summary>Load translations from a TSV stream (also used by tests).</summary>
    public static void Load(Stream stream)
    {
        using var reader = new StreamReader(stream, Encoding.UTF8);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            if (line.Length == 0 || line[0] == '#') continue;
            int tab = line.IndexOf('\t');
            if (tab <= 0) continue;
            string english = Unescape(line[..tab]);
            string translation = Unescape(line[(tab + 1)..]);
            if (translation.Length == 0 || translation == english) continue;
            if (Regex.IsMatch(english, @"\{\d+\}"))
                Templates.Add((TemplatePattern(english), translation, Regex.Replace(english, @"\{\d+\}", "").Length));
            else
                Exact[english] = translation;
        }
        // Most specific first: "Page {0} · subpage {1}" before "Page {0}", which
        // would otherwise take the whole rest as its placeholder.
        Templates.Sort((a, b) => b.Literal.CompareTo(a.Literal));
    }

    private static string Unescape(string text) => text.Replace("\\n", "\n").Replace("\\t", "\t");

    private static Regex TemplatePattern(string english)
    {
        var pattern = new StringBuilder("^");
        int position = 0;
        foreach (Match placeholder in Regex.Matches(english, @"\{(\d+)\}"))
        {
            pattern.Append(Regex.Escape(english[position..placeholder.Index]));
            pattern.Append("(?<p").Append(placeholder.Groups[1].Value).Append(">.*?)");
            position = placeholder.Index + placeholder.Length;
        }
        pattern.Append(Regex.Escape(english[position..])).Append('$');
        return new Regex(pattern.ToString(), RegexOptions.Singleline | RegexOptions.CultureInvariant);
    }

    /// <summary>The translation of a text, or the text itself.</summary>
    public static string Translate(string text)
    {
        if (string.IsNullOrEmpty(text) || Language == English && Exact.Count == 0) return text;
        if (TranslateOne(text) is { } whole) return whole;
        if (text.Contains('\n'))
        {
            string[] lines = text.Split('\n');
            bool changed = false;
            for (int i = 0; i < lines.Length; i++)
            {
                if (TranslateOne(lines[i]) is { } translated)
                {
                    lines[i] = translated;
                    changed = true;
                }
            }
            if (changed) return string.Join('\n', lines);
        }
        return text;
    }

    private static string? TranslateOne(string text)
    {
        if (text.Length == 0) return null;
        if (Exact.TryGetValue(text, out string? exact)) return exact;
        string trimmed = text.Trim();
        if (trimmed.Length != text.Length && trimmed.Length > 0)
        {
            if (TranslateOne(trimmed) is not { } inner) return null;
            int start = text.IndexOf(trimmed, StringComparison.Ordinal);
            return text[..start] + inner + text[(start + trimmed.Length)..];
        }
        foreach (var (pattern, translation, _) in Templates)
        {
            Match match = pattern.Match(text);
            if (!match.Success) continue;
            return Regex.Replace(translation, @"\{(\d+)\}", placeholder =>
            {
                Group value = match.Groups["p" + placeholder.Groups[1].Value];
                return value.Success ? Translate(value.Value) : placeholder.Value;
            });
        }
        return null;
    }

    private static void Watch<T>(AvaloniaProperty property) where T : AvaloniaObject
    {
        property.Changed.AddClassHandler<T>((target, change) =>
        {
            if (_applying || change.NewValue is not string text) return;
            string translated = Translate(text);
            if (ReferenceEquals(translated, text) || translated == text) return;
            _applying = true;
            try
            {
                // Keeps bindings and styles in place: only the shown value changes.
                target.SetCurrentValue(property, translated);
            }
            finally
            {
                _applying = false;
            }
        });
    }
}
