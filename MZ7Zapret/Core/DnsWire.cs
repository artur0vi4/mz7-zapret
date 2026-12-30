using System.Buffers.Binary;
using System.Net;
using System.Text;

namespace MZ7Zapret.Core;

public sealed class DnsAnswerInfo
{
    public string Name { get; set; } = "";
    public ushort Type { get; set; }
    public uint Ttl { get; set; }
    public string Data { get; set; } = "";
}

/// <summary>Минимальный DNS wire-format: сборка запроса, разбор ответа, служебные пакеты.</summary>
public static class DnsWire
{
    public static byte[] BuildQuery(string name, ushort qtype, ushort id)
    {
        var labels = name.Trim().TrimEnd('.').Split('.', StringSplitOptions.RemoveEmptyEntries);
        var buf = new List<byte>(64);
        buf.Add((byte)(id >> 8));
        buf.Add((byte)(id & 0xFF));
        buf.Add(0x01); buf.Add(0x00);       // RD
        buf.Add(0x00); buf.Add(0x01);       // QDCOUNT = 1
        buf.Add(0); buf.Add(0); buf.Add(0); buf.Add(0); buf.Add(0); buf.Add(0);
        foreach (var label in labels)
        {
            var bytes = Encoding.ASCII.GetBytes(label);
            if (bytes.Length is 0 or > 63) continue;
            buf.Add((byte)bytes.Length);
            buf.AddRange(bytes);
        }
        buf.Add(0);
        buf.Add((byte)(qtype >> 8)); buf.Add((byte)(qtype & 0xFF));
        buf.Add(0x00); buf.Add(0x01);       // QCLASS = IN
        return buf.ToArray();
    }

    public static bool TryParseQuery(byte[]? msg, out string qname, out ushort qtype)
    {
        qname = "";
        qtype = 0;
        if (msg == null || msg.Length < 17) return false;
        if ((msg[2] & 0x80) != 0) return false; // это ответ, не запрос
        int qd = ReadU16(msg, 4);
        if (qd < 1) return false;
        int pos = 12;
        var sb = new StringBuilder();
        int guard = 0;
        while (pos < msg.Length && guard++ < 128)
        {
            int len = msg[pos];
            if (len == 0) { pos++; break; }
            if ((len & 0xC0) != 0) return false;
            if (pos + 1 + len > msg.Length) return false;
            if (sb.Length > 0) sb.Append('.');
            sb.Append(Encoding.ASCII.GetString(msg, pos + 1, len));
            pos += 1 + len;
            if (sb.Length > 253) return false;
        }
        if (pos + 4 > msg.Length || sb.Length == 0) return false;
        qtype = ReadU16(msg, pos);
        qname = sb.ToString().ToLowerInvariant();
        return true;
    }

    private static int SkipName(byte[] msg, int pos)
    {
        int guard = 0;
        while (pos < msg.Length && guard++ < 128)
        {
            int len = msg[pos];
            if (len == 0) return pos + 1;
            if ((len & 0xC0) == 0xC0) return pos + 2;
            if ((len & 0xC0) != 0) return -1;
            pos += 1 + len;
            if (pos > msg.Length) return -1;
        }
        return -1;
    }

    public static bool TryParseAnswers(byte[] msg, out int rcode, out List<DnsAnswerInfo> answers, out uint minTtl)
    {
        rcode = msg.Length > 3 ? (msg[3] & 0x0F) : -1;
        answers = new List<DnsAnswerInfo>();
        minTtl = uint.MaxValue;
        if (msg.Length < 12) return false;
        int qd = ReadU16(msg, 4);
        int an = ReadU16(msg, 6);
        int pos = 12;
        for (int i = 0; i < qd; i++)
        {
            pos = SkipName(msg, pos);
            if (pos < 0 || pos + 4 > msg.Length) return false;
            pos += 4;
        }
        for (int i = 0; i < an; i++)
        {
            pos = SkipName(msg, pos);
            if (pos < 0 || pos + 10 > msg.Length) break;
            ushort type = ReadU16(msg, pos);
            uint ttl = ReadU32(msg, pos + 4);
            int rdlen = ReadU16(msg, pos + 8);
            pos += 10;
            if (pos + rdlen > msg.Length) break;
            string data = "";
            try
            {
                if (type == 1 && rdlen == 4) data = new IPAddress(msg.AsSpan(pos, 4)).ToString();
                else if (type == 28 && rdlen == 16) data = new IPAddress(msg.AsSpan(pos, 16)).ToString();
            }
            catch { }
            answers.Add(new DnsAnswerInfo { Type = type, Ttl = ttl, Data = data });
            if (type is 1 or 28 or 5 or 12) minTtl = Math.Min(minTtl, ttl);
            pos += rdlen;
        }
        if (minTtl == uint.MaxValue) minTtl = 60;
        return true;
    }

    public static bool HasAddressAnswer(byte[] msg, out int rcode, out int addressCount)
    {
        addressCount = 0;
        if (!TryParseAnswers(msg, out rcode, out var answers, out _)) return false;
        foreach (var a in answers) if (a.Type is 1 or 28) addressCount++;
        return rcode == 0 && addressCount > 0;
    }

    /// <summary>Ответ SERVFAIL с тем же ID и вопросом (когда ни один upstream не ответил).</summary>
    public static byte[] BuildServFail(byte[] query)
    {
        int qEnd = QuestionEnd(query);
        var resp = new byte[Math.Max(12, qEnd)];
        if (query.Length >= 12) Array.Copy(query, resp, Math.Min(query.Length, resp.Length));
        else return new byte[] { 0, 0, 0x81, 0x82, 0, 1, 0, 0, 0, 0, 0, 0 };
        resp[2] = (byte)(0x80 | 0x00 | (query[2] & 0x01)); // QR + RD
        resp[3] = 0x82; // RA + RCODE=2 (SERVFAIL)
        resp[6] = 0; resp[7] = 0; resp[8] = 0; resp[9] = 0; resp[10] = 0; resp[11] = 0;
        return resp;
    }

    /// <summary>Усечённый ответ (TC=1), чтобы клиент повторил запрос по TCP.</summary>
    public static byte[] BuildTruncated(byte[] query)
    {
        int qEnd = QuestionEnd(query);
        var resp = new byte[Math.Max(12, qEnd)];
        if (query.Length >= 12) Array.Copy(query, resp, Math.Min(query.Length, resp.Length));
        resp[2] = (byte)(0x80 | 0x02 | (query[2] & 0x01)); // QR + TC + RD
        resp[3] = 0x80; // RA
        resp[6] = 0; resp[7] = 0; resp[8] = 0; resp[9] = 0; resp[10] = 0; resp[11] = 0;
        return resp;
    }

    private static int QuestionEnd(byte[] msg)
    {
        if (msg.Length < 12) return 12;
        int pos = 12;
        int guard = 0;
        while (pos < msg.Length && guard++ < 128)
        {
            int len = msg[pos];
            if (len == 0) { pos++; break; }
            if ((len & 0xC0) != 0) return Math.Min(msg.Length, pos + 2);
            pos += 1 + len;
        }
        pos += 4; // qtype + qclass
        return Math.Min(msg.Length, pos);
    }

    public static ushort ReadU16(byte[] b, int offset) => BinaryPrimitives.ReadUInt16BigEndian(b.AsSpan(offset, 2));
    private static uint ReadU32(byte[] b, int offset) => BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(offset, 4));
}
