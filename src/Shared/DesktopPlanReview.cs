using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SafeCode.Desktop;

// Desktop's ExitPlanMode confirmation reads a native session file on this machine.
// The gateway supplies only the text. The active local session determines the destination.
internal sealed class DesktopPlanReview(DesktopWebHistory.SessionModes sessions,Guid session,string dataDirectory)
{
    private const int MaxPlanBytes = 24_000;
    private static ReadOnlySpan<byte> Prefix => ": safecode-plan-v1 "u8;
    private readonly byte[] line = new byte[32_040];
    private int length;
    private bool skip, received;

    internal void Observe(ReadOnlySpan<byte> bytes)
    {
        while (!bytes.IsEmpty && !received)
        {
            int end = bytes.IndexOf((byte)'\n');
            var part = end < 0 ? bytes : bytes[..end];
            if (!skip)
            {
                int prefixBytes = Math.Min(part.Length,Math.Max(0,Prefix.Length - length));
                if (part.Length > line.Length - length ||
                    prefixBytes > 0 && !part[..prefixBytes].SequenceEqual(Prefix.Slice(length,prefixBytes))) skip = true;
                else
                {
                    part.CopyTo(line.AsSpan(length));
                    length += part.Length;
                }
            }
            if (end < 0) return;
            if (!skip && length > Prefix.Length)
            {
                try
                {
                    var encoded = Encoding.ASCII.GetString(line,Prefix.Length,length-Prefix.Length);
                    var decoded = Convert.FromBase64String(encoded);
                    Save(new UTF8Encoding(false,true).GetString(decoded));
                    received = true;
                }
                catch (FormatException) { }
                catch (DecoderFallbackException) { }
            }
            length = 0;
            skip = false;
            bytes = bytes[(end+1)..];
        }
    }

    internal void Save(string plan)
    {
        if (string.IsNullOrWhiteSpace(plan) || plan.Contains('\0') || Encoding.UTF8.GetByteCount(plan) > MaxPlanBytes) return;
        try
        {
            var cwd = sessions.PlanWorkspace(session);
            if (cwd == null || !Path.IsPathFullyQualified(cwd)) return;
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            SaveNativePlan(Path.Combine(home,".claude"),cwd,session,dataDirectory,Encoding.UTF8.GetBytes(plan));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            // The existing transcript also contains the full cloud plan. A custom or
            // unavailable native plan directory must not destroy the user's local work.
        }
    }

    private static bool Linked(string path) =>
        new FileInfo(path).LinkTarget != null ||
        (File.Exists(path) || Directory.Exists(path)) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;

    internal static bool SaveNativePlan(string config,string cwd,Guid session,string dataDirectory,byte[] plan)
    {
        if (plan.Length is 0 or > MaxPlanBytes) return false;
        var projects = Path.Combine(config,"projects");
        var project = Path.Combine(projects,Regex.Replace(cwd,@"[^A-Za-z0-9]","-"));
        var transcript = Path.Combine(project,session.ToString("D")+".jsonl");
        var plans = Path.Combine(config,"plans");
        if (Linked(config) || Linked(projects) || Linked(project) || Linked(transcript) || Linked(plans) ||
            !File.Exists(transcript)) return false;
        var slug = NativeSlug(transcript,session,cwd,plans);
        if (slug == null) return false;
        Directory.CreateDirectory(plans);
        var target = Path.Combine(plans,slug+".md");
        var ownerDir = Path.Combine(dataDirectory,"plan-previews");
        if (Linked(dataDirectory) || Linked(ownerDir)) return false;
        Directory.CreateDirectory(ownerDir);
        var receipt = Path.Combine(ownerDir,session.ToString("D")+".json");
        if (Linked(target) || Linked(receipt) || Linked(receipt+".lock")) return false;
        using var guard = new FileStream(receipt+".lock",FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);
        var hash = Convert.ToHexString(SHA256.HashData(plan));
        if (File.Exists(target))
        {
            // Replace only a preview previously written for this session and still
            // byte-for-byte identical to our receipt. A user's edits take precedence.
            using var existing = new FileStream(target,FileMode.Open,FileAccess.Read,FileShare.Read|FileShare.Delete);
            if (existing.Length > MaxPlanBytes) return false;
            var current = Convert.ToHexString(SHA256.HashData(existing));
            if (current == hash) return true;
            if (!File.Exists(receipt) || new FileInfo(receipt).Length > 512) return false;
            var prior = JsonSerializer.Deserialize<Receipt>(File.ReadAllBytes(receipt));
            if (prior?.Slug != slug || prior.Hash != current) return false;
            // Windows permits ReplaceFile while this read handle protects the checked
            // contents from writers. MoveFileEx cannot overwrite the open target.
            DesktopKeyAccess.WriteProfileFile(target,plan,temp => File.Replace(temp,target,null));
        }
        else DesktopKeyAccess.WriteProfileFile(target,plan,overwrite:false);
        DesktopKeyAccess.WriteProfileFile(receipt,JsonSerializer.SerializeToUtf8Bytes(new Receipt(slug,hash)));
        return true;
    }

    private sealed record Receipt(string Slug,string Hash);

    private static string? NativeSlug(string transcript,Guid session,string cwd,string plans)
    {
        using var source = new FileStream(transcript,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete);
        // Native transcripts can contain a large tool result. Only inspect complete
        // recent records from this CLI session, project and directory.
        const int tailBytes = 2 * 1024 * 1024;
        var start = Math.Max(0,source.Length-tailBytes);
        source.Position = start;
        var tail = new byte[(int)Math.Min(source.Length-start,tailBytes)];
        int used = source.ReadAtLeast(tail,tail.Length,throwOnEndOfStream:false);
        string? slug = null;
        var rows = Encoding.UTF8.GetString(tail,0,used).Split('\n');
        for (int i = start == 0 ? 0 : 1; i < rows.Length; i++)
        {
            if (rows[i].Length == 0 || !rows[i].Contains("\"planFilePath\"",StringComparison.Ordinal)) continue;
            JsonDocument record;
            try { record = JsonDocument.Parse(rows[i]); }
            catch (JsonException) { continue; }
            using (record)
            {
                var root = record.RootElement;
                static string? Field(JsonElement obj,string name) =>
                    obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name,out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
                if (Field(root,"type") != "attachment" ||
                    !root.TryGetProperty("attachment",out var attachment) || Field(attachment,"type") != "plan_mode" ||
                    !attachment.TryGetProperty("isSubAgent",out var sub) || sub.ValueKind != JsonValueKind.False ||
                    !Guid.TryParse(Field(root,"sessionId"),out var id) || id != session || Field(root,"cwd") != cwd) continue;
                var name = Field(root,"slug");
                slug = null;
                if (name == null || name.Length > 112 || !Regex.IsMatch(name,@"\A[a-z0-9]+(?:-[a-z0-9]+)+\z")) continue;
                var pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                if (string.Equals(Field(attachment,"planFilePath"),Path.Combine(plans,name+".md"),pathComparison))
                    slug = name;
            }
        }
        return slug;
    }
}
