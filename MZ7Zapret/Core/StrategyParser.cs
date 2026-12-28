using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace MZ7Zapret.Core;

public sealed class ParsedStrategy
{
    public string FileName { get; set; } = "";
    public string BatPath { get; set; } = "";
    public List<string> Args { get; set; } = new();
    public string? Error { get; set; }
    public bool Ok => Error == null && Args.Count > 0;
}

/// <summary>Разбирает .bat стратегии Flowseal в список аргументов winws2 (аналог service.bat install).</summary>
public static class StrategyParser
{
    public static ParsedStrategy Parse(string root, string fileName)
    {
        var res = new ParsedStrategy { FileName = fileName, BatPath = Path.Combine(root, fileName) };
        try
        {
            if (!File.Exists(res.BatPath)) { res.Error = "Файл стратегии не найден"; return res; }
            var lines = File.ReadAllLines(res.BatPath, Encoding.UTF8);
            var (tail, lineIndex) = ExtractStartTail(lines);
            if (tail == null) { res.Error = "В .bat не найдена команда запуска winws2.exe"; return res; }

            tail = SubstituteVariables(tail, root);
            res.Args = SplitArgs(tail);
            // убираем пустые аргументы
            res.Args = res.Args.Where(a => !string.IsNullOrWhiteSpace(a)).ToList();
            if (res.Args.Count == 0) res.Error = "Пустой список аргументов";
        }
        catch (Exception ex)
        {
            res.Error = ex.Message;
        }
        return res;
    }

    private static (string? tail, int index) ExtractStartTail(string[] lines)
    {
        for (int i = 0; i < lines.Length; i++)
        {
            var raw = lines[i];
            var trimmed = raw.TrimStart();
            if (!trimmed.StartsWith("start ", StringComparison.OrdinalIgnoreCase)) continue;
            int idx = raw.IndexOf("winws2.exe", StringComparison.OrdinalIgnoreCase);
            if (idx < 0) continue;

            var sb = new StringBuilder();
            string cur = raw[(idx + "winws2.exe".Length)..].TrimStart();
            if (cur.StartsWith("\"")) cur = cur[1..]; // закрывающая кавычка пути к exe
            int guard = 0;
            while (guard++ < 200)
            {
                cur = cur.TrimEnd();
                bool cont = cur.EndsWith("^");
                if (cont) cur = cur[..^1];
                sb.Append(cur).Append(' ');
                if (!cont) break;
                // как for /f в service.bat: пустые строки пропускаются
                i++;
                while (i < lines.Length && lines[i].Trim().Length == 0) i++;
                if (i >= lines.Length) break;
                cur = lines[i];
            }
            return (sb.ToString(), i);
        }
        return (null, -1);
    }

    private static string SubstituteVariables(string tail, string root)
    {
        string bin = root.TrimEnd('\\') + @"\bin\";
        string lists = root.TrimEnd('\\') + @"\lists\";
        string lua = root.TrimEnd('\\') + @"\lua\";
        tail = Regex.Replace(tail, "%~~dp0%", "", RegexOptions.IgnoreCase);
        tail = tail.Replace("%~dp0", root.TrimEnd('\\') + @"\", StringComparison.OrdinalIgnoreCase);

        var (gfTcp, gfUdp) = ReadGameFilter(root);
        var (wsOptions, wsProfile) = ReadYoutubeWs(root);

        var vars = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["BIN"] = bin,
            ["LISTS"] = lists,
            ["LUA"] = lua,
            ["GameFilterTCP"] = gfTcp,
            ["GameFilterUDP"] = gfUdp,
            ["GameFilter"] = gfTcp + "," + gfUdp,
            ["YoutubeWSOptions"] = wsOptions,
            ["YoutubeWSProfile"] = wsProfile,
        };

        tail = Regex.Replace(tail, "%([A-Za-z_][A-Za-z0-9_]*)%", m =>
        {
            var name = m.Groups[1].Value;
            return vars.TryGetValue(name, out var v) ? v : "";
        });
        return tail;
    }

    /// <summary>Аналог load_game_filter из service.bat (utils\game_filter.enabled).</summary>
    public static (string tcp, string udp) ReadGameFilter(string root)
    {
        string file = Path.Combine(root, "utils", "game_filter.enabled");
        string mode = "disabled";
        string tcpRange = "1024-65535";
        string udpRange = "1024-65535";
        try
        {
            if (File.Exists(file))
            {
                string? tcpCandidate = null, udpCandidate = null;
                foreach (var raw in File.ReadAllLines(file))
                {
                    int eq = raw.IndexOf('=');
                    if (eq <= 0) continue;
                    string key = raw[..eq].Trim();
                    string val = raw[(eq + 1)..].Trim();
                    if (key.Equals("mode", StringComparison.OrdinalIgnoreCase)) mode = val.ToLowerInvariant();
                    else if (key.Equals("all", StringComparison.OrdinalIgnoreCase)) mode = "all";
                    else if (key.Equals("tcp", StringComparison.OrdinalIgnoreCase)) { if (val.Length == 0) mode = "tcp"; else tcpCandidate = val; }
                    else if (key.Equals("udp", StringComparison.OrdinalIgnoreCase)) { if (val.Length == 0) mode = "udp"; else udpCandidate = val; }
                }
                if (tcpCandidate != null && ValidateRange(tcpCandidate, out var v)) tcpRange = v;
                if (udpCandidate != null && ValidateRange(udpCandidate, out var v2)) udpRange = v2;
            }
        }
        catch { }

        return mode switch
        {
            "all" => (tcpRange, udpRange),
            "tcp" => (tcpRange, "12"),
            "udp" => ("12", udpRange),
            _ => ("12", "12")
        };
    }

    public static bool ValidateRange(string input, out string validated)
    {
        validated = "";
        var compact = input.Replace(" ", "");
        if (compact.Length == 0) return false;
        foreach (var item in compact.Split(','))
        {
            var m = Regex.Match(item, @"^([1-9][0-9]{0,4})(?:-([1-9][0-9]{0,4}))?$");
            if (!m.Success) return false;
            int a = int.Parse(m.Groups[1].Value);
            int b = m.Groups[2].Success ? int.Parse(m.Groups[2].Value) : a;
            if (a > 65535 || b > 65535 || a > b) return false;
        }
        validated = compact;
        return true;
    }

    /// <summary>Аналог load_youtube_ws из service.bat (utils\youtube_ws.enabled).</summary>
    public static (string options, string profile) ReadYoutubeWs(string root)
    {
        string file = Path.Combine(root, "utils", "youtube_ws.enabled");
        string requested = "ws-disorder";
        try
        {
            if (File.Exists(file))
            {
                foreach (var raw in File.ReadAllLines(file))
                {
                    var m = Regex.Match(raw.Trim(), @"^mode=([a-z][a-z0-9\-]*)$", RegexOptions.IgnoreCase);
                    if (m.Success) requested = m.Groups[1].Value.ToLowerInvariant();
                }
            }
            else
            {
                try { File.WriteAllText(file, "mode=ws-disorder\r\n"); } catch { }
            }
        }
        catch { }

        if (requested is not ("ws-fake" or "ws-disorder" or "ws-disorder2"))
            return ("", ""); // неизвестный режим = disabled (как в service.bat)

        string options = "--wf-tcp-empty=1 --ipcache-hostname=1 --lua-init=@\"..\\lua\\wssize-compensate.lua\" --lua-init=@\"..\\lua\\wssize-retry.lua\"";
        string actions = requested switch
        {
            "ws-fake" => "--lua-desync=fake:blob=gz:tcp_seq=-10000:tcp_ack=-66000:ip_id=zero:repeats=5 --lua-desync=multidisorder:pos=1,midsld:ip_id=zero",
            "ws-disorder" => "--lua-desync=multidisorder:pos=1,midsld-1:ip_id=zero",
            "ws-disorder2" => "--lua-desync=multidisorder:pos=1,sld+2,midsld+2,endhost-3:ip_id=zero",
            _ => ""
        };
        if (requested == "ws-fake") options += " --blob=gz:0x00000000";
        string profile = "--name=GooglevideoWS --filter-tcp=443 --hostlist-domains=googlevideo.com --payload=all --in-range=-s1 --lua-desync=wssize_first_retry --lua-desync=wssize_compensate --in-range=x --lua-desync=wssize:wsize=1:scale=1 --payload=tls_client_hello " + actions + " --new";
        return (options, profile);
    }

    private static List<string> SplitArgs(string commandLine)
    {
        var result = new List<string>();
        if (string.IsNullOrEmpty(commandLine)) return result;
        var cur = new StringBuilder();
        bool inQuotes = false;
        int i = 0;
        while (i < commandLine.Length)
        {
            char c = commandLine[i];
            if (char.IsWhiteSpace(c) && !inQuotes)
            {
                if (cur.Length > 0) { result.Add(cur.ToString()); cur.Clear(); }
                i++;
                continue;
            }
            if (c == '\\')
            {
                int bs = 0;
                while (i < commandLine.Length && commandLine[i] == '\\') { bs++; i++; }
                if (i < commandLine.Length && commandLine[i] == '"')
                {
                    cur.Append('\\', bs / 2);
                    if (bs % 2 == 1) { cur.Append('"'); i++; }
                    else { inQuotes = !inQuotes; i++; }
                }
                else cur.Append('\\', bs);
                continue;
            }
            if (c == '"') { inQuotes = !inQuotes; i++; continue; }
            cur.Append(c);
            i++;
        }
        if (cur.Length > 0) result.Add(cur.ToString());
        return result;
    }

    /// <summary>Экранирует аргумент по правилам CommandLineToArgvW / CRT.</summary>
    public static string QuoteArg(string arg)
    {
        if (arg.Length == 0) return "\"\"";
        if (!arg.Any(c => char.IsWhiteSpace(c) || c == '"')) return arg;
        var sb = new StringBuilder();
        sb.Append('"');
        int backslashes = 0;
        foreach (char c in arg)
        {
            if (c == '\\') { backslashes++; continue; }
            if (c == '"')
            {
                sb.Append('\\', backslashes * 2 + 1);
                sb.Append('"');
                backslashes = 0;
                continue;
            }
            if (backslashes > 0) { sb.Append('\\', backslashes); backslashes = 0; }
            sb.Append(c);
        }
        if (backslashes > 0) sb.Append('\\', backslashes * 2);
        sb.Append('"');
        return sb.ToString();
    }

    public static string BuildCommandLine(IEnumerable<string> args) => string.Join(" ", args.Select(QuoteArg));

}
