using System.Text;
using System.Text.RegularExpressions;

namespace Local_AI_Translate;

/// <summary>Text aus PDFs und Texterkennung aufbereiten: harte Zeilenumbrüche innerhalb von Absätzen entfernen.</summary>
internal static class TextLines
{
    private static readonly Regex Hyphenation = new(@"(\p{Ll})-\n(\p{Ll})", RegexOptions.Compiled);
    private static readonly Regex ListItem = new(@"^([-•*–·▪]|\d+[.)]\s)", RegexOptions.Compiled);

    /// <summary>
    /// Harte Zeilenumbrüche innerhalb von Absätzen (typisch beim Kopieren aus PDFs und bei der Texterkennung) entfernen.
    /// Leerzeilen bleiben Absätze; Zeilen nach Satzende und Aufzählungen bleiben eigene Zeilen; „Wort-\nende“ → „Wortende“.
    /// Zwischen zwei Zeilen in chinesischer/japanischer Schrift kommt kein Leerzeichen.
    /// </summary>
    public static string Join(string text)
    {
        text = text.Replace("\r\n", "\n").Replace('\r', '\n');
        text = Hyphenation.Replace(text, "$1$2");
        string[] lines = text.Split('\n');
        var result = new StringBuilder();
        for (int i = 0; i < lines.Length; i++)
        {
            string line = lines[i].TrimEnd();
            result.Append(line);
            if (i == lines.Length - 1) break;
            string next = lines[i + 1].TrimStart();
            bool paragraph = line.Length == 0 || next.Length == 0;
            bool sentenceEnd = line.Length > 0 && ".!?:;。！？：".Contains(line[^1]);
            bool listItem = ListItem.IsMatch(next);
            if (paragraph || sentenceEnd || listItem) result.Append('\n');
            else if (!(IsCjk(line[^1]) && IsCjk(next[0]))) result.Append(' ');
        }
        return result.ToString().Trim();
    }

    /// <summary>Zeichen der chinesischen/japanischen Schrift (Kana, Kanji, Satzzeichen, Vollbreite).</summary>
    private static bool IsCjk(char c) =>
        c is >= '　' and <= 'ヿ' or >= '㐀' and <= '䶿' or >= '一' and <= '鿿' or >= '＀' and <= '￯';
}
