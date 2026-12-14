using System.Security.Cryptography;
using System.Text;

namespace OpenClaw.Core.Models;

/// <summary>Identifiers and schemas are hashed before they reach usage or audit buffers.</summary>
public sealed record HarnessAdvertisedTool(string NameSha256, string DescriptionSha256,
    string? ParametersSha256, string? ReturnSha256);

public sealed record HarnessCallExposure(string ToolsetSha256, HarnessAdvertisedTool[] Tools,
    IReadOnlyList<string>? VisibleSkillIds, string? ReportedModelSha256)
{
    public const int MaxEntries = 256;

    public static string Digest(string value) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    public static string ToolsetDigest(IEnumerable<HarnessAdvertisedTool> tools)
    {
        var text = new StringBuilder("openclaw-advertised-tools/v1\n");
        foreach (var tool in tools)
        {
            text.Append(tool.NameSha256).Append(':').Append(tool.DescriptionSha256).Append(':')
                .Append(tool.ParametersSha256).Append(':').Append(tool.ReturnSha256).Append('\n');
        }
        return Digest(text.ToString());
    }

    internal static bool IsDigest(string? value) =>
        value is { Length: 64 } && value.All(char.IsAsciiHexDigitLower);

    internal bool IsValid() =>
        Tools is { Length: <= MaxEntries } && Tools.All(t => t is not null &&
            IsDigest(t.NameSha256) && IsDigest(t.DescriptionSha256) &&
            (t.ParametersSha256 is null || IsDigest(t.ParametersSha256)) &&
            (t.ReturnSha256 is null || IsDigest(t.ReturnSha256))) &&
        (VisibleSkillIds is null || VisibleSkillIds.Count <= MaxEntries && VisibleSkillIds.All(IsDigest)) &&
        (ReportedModelSha256 is null || IsDigest(ReportedModelSha256)) && ToolsetSha256 == ToolsetDigest(Tools);
}

public sealed record HarnessToolEvidence(string? DataCoverage = null, string? SkillId = null,
    string? SkillInstructionsSha256 = null)
{
    public const string Complete = "complete";
    public const string Partial = "partial";

    internal bool IsValidFor(string name) => name switch
    {
        "read_file" or "web_fetch" => DataCoverage is Complete or Partial &&
            SkillId is null && SkillInstructionsSha256 is null,
        "load_skill" => DataCoverage is null && HarnessCallExposure.IsDigest(SkillId) &&
            HarnessCallExposure.IsDigest(SkillInstructionsSha256),
        _ => false
    };
}
