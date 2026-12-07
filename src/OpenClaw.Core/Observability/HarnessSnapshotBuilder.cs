using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using OpenClaw.Core.Models;

namespace OpenClaw.Core.Observability;

/// <summary>Builds a versioned manifest of hashed inputs without retaining their source text.</summary>
public sealed class HarnessSnapshotBuilder
{
    private const int MaximumEntries = 4096;
    private const int MaximumLabelLength = 256;
    private const string IdPrefix = "hs_";
    private const int IdDigestLength = 32;
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private readonly string _runtime;
    private readonly Dictionary<(string Kind, string Name), HarnessSnapshotInput> _inputs = [];
    private readonly HashSet<string> _missingInputs = new(StringComparer.Ordinal);

    public HarnessSnapshotBuilder(string runtime)
    {
        if (!IsSupportedRuntime(runtime))
            throw new ArgumentException("Unsupported harness snapshot runtime.", nameof(runtime));

        _runtime = runtime;
    }

    public HarnessSnapshotBuilder AddContent(string kind, string name, string content)
    {
        if (!IsLabel(kind))
            throw new ArgumentException("Invalid harness input kind.", nameof(kind));
        if (!IsLabel(name))
            throw new ArgumentException("Invalid harness input name.", nameof(name));
        ArgumentNullException.ThrowIfNull(content);

        if (_inputs.ContainsKey((kind, name)))
            throw new ArgumentException("Harness input kind and name must be unique.", nameof(name));

        EnsureRoom();
        _inputs.Add((kind, name), new HarnessSnapshotInput
        {
            Kind = kind,
            Name = name,
            ContentSha256 = Sha256Hex(content),
            ContentLength = content.Length
        });

        return this;
    }

    public HarnessSnapshotBuilder AddSetting(string name, string value)
        => AddContent(HarnessSnapshotInputKinds.Setting, name, value);

    public HarnessSnapshotBuilder AddSetting(string name, bool value)
        => AddSetting(name, value ? "true" : "false");

    public HarnessSnapshotBuilder AddSetting(string name, long value)
        => AddSetting(name, value.ToString(CultureInfo.InvariantCulture));

    public HarnessSnapshotBuilder MarkMissing(string name)
    {
        if (!IsLabel(name))
            throw new ArgumentException("Invalid missing harness input name.", nameof(name));

        if (!_missingInputs.Contains(name))
        {
            EnsureRoom();
            _missingInputs.Add(name);
        }

        return this;
    }

    public HarnessSnapshot Build(DateTimeOffset? createdAtUtc = null)
    {
        var inputs = OrderInputs(_inputs.Values).ToArray();
        var missing = _missingInputs.Order(StringComparer.Ordinal).ToArray();
        return new HarnessSnapshot
        {
            Id = HashManifest(_runtime, inputs, missing),
            Runtime = _runtime,
            Coverage = ResolveCoverage(missing.Length),
            Inputs = Array.AsReadOnly(inputs),
            MissingInputs = Array.AsReadOnly(missing),
            CreatedAtUtc = (createdAtUtc ?? DateTimeOffset.UtcNow).ToUniversalTime()
        };
    }

    public static string ComputeId(string runtime, IReadOnlyList<HarnessSnapshotInput> inputs, IReadOnlyList<string> missingInputs)
    {
        if (!IsSupportedRuntime(runtime))
            throw new ArgumentException("Unsupported harness snapshot runtime.", nameof(runtime));
        if (!HasValidInputs(inputs, missingInputs))
            throw new ArgumentException("Harness snapshot inputs are invalid or exceed the entry limit.");

        return HashManifest(runtime, OrderInputs(inputs), missingInputs.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal));
    }

    /// <summary>
    /// Validates the manifest shape and checks the versioned identity digest. Creation time and source
    /// lengths are not part of the digest and must not be treated as verified audit or retention metadata.
    /// </summary>
    public static bool VerifyId(HarnessSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return snapshot.SchemaVersion == HarnessSnapshot.CurrentSchemaVersion &&
            IsWellFormedId(snapshot.Id) &&
            IsSupportedRuntime(snapshot.Runtime) &&
            HasValidInputs(snapshot.Inputs, snapshot.MissingInputs) &&
            snapshot.Coverage == ResolveCoverage(snapshot.MissingInputs.Count) &&
            snapshot.MissingInputs.Distinct(StringComparer.Ordinal).Count() == snapshot.MissingInputs.Count &&
            snapshot.Id == HashManifest(snapshot.Runtime, OrderInputs(snapshot.Inputs), snapshot.MissingInputs.Order(StringComparer.Ordinal));
    }

    public static bool IsWellFormedId(string? id)
        => id is not null && id.StartsWith(IdPrefix, StringComparison.Ordinal) &&
            IsLowerHex(id.AsSpan(IdPrefix.Length), IdDigestLength);

    private static bool HasValidInputs(IReadOnlyList<HarnessSnapshotInput>? inputs, IReadOnlyList<string>? missingInputs)
    {
        if (inputs is null || missingInputs is null ||
            inputs.Count > MaximumEntries || missingInputs.Count > MaximumEntries - inputs.Count)
        {
            return false;
        }

        var keys = new HashSet<(string Kind, string Name)>();
        foreach (var input in inputs)
        {
            if (input is null || !IsLabel(input.Kind) || !IsLabel(input.Name) ||
                input.ContentLength < 0 || !IsLowerHex(input.ContentSha256.AsSpan(), 64) ||
                !keys.Add((input.Kind, input.Name)))
            {
                return false;
            }
        }

        return missingInputs.All(IsLabel);
    }

    private static IOrderedEnumerable<HarnessSnapshotInput> OrderInputs(IEnumerable<HarnessSnapshotInput> inputs)
        => inputs.OrderBy(static input => input.Kind, StringComparer.Ordinal)
            .ThenBy(static input => input.Name, StringComparer.Ordinal);

    private static string HashManifest(string runtime, IEnumerable<HarnessSnapshotInput> inputs, IEnumerable<string> missingInputs)
    {
        var preimage = new StringBuilder("openclaw-harness-snapshot/v1\n");
        preimage.Append(runtime).Append('\n');
        foreach (var input in inputs)
        {
            preimage.Append("input\n").Append(input.Kind).Append('\n').Append(input.Name)
                .Append('\n').Append(input.ContentSha256).Append('\n');
        }

        foreach (var name in missingInputs)
            preimage.Append("missing\n").Append(name).Append('\n');

        return IdPrefix + Sha256Hex(preimage.ToString())[..IdDigestLength];
    }

    private static string Sha256Hex(string value)
        => Convert.ToHexStringLower(SHA256.HashData(Utf8.GetBytes(value)));

    private static bool IsSupportedRuntime(string? runtime)
        => runtime is HarnessSnapshotRuntimes.Native or HarnessSnapshotRuntimes.Maf;

    private static string ResolveCoverage(int missingCount)
        => missingCount == 0 ? HarnessSnapshotCoverage.Complete : HarnessSnapshotCoverage.Incomplete;

    private static bool IsLabel(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > MaximumLabelLength ||
            value.AsSpan().IndexOfAny('\r', '\n') >= 0)
        {
            return false;
        }

        // Reject malformed UTF-16 so different strings cannot hash as the same replacement character.
        try
        {
            Utf8.GetByteCount(value);
            return true;
        }
        catch (EncoderFallbackException)
        {
            return false;
        }
    }

    private static bool IsLowerHex(ReadOnlySpan<char> value, int length)
    {
        if (value.Length != length)
            return false;

        foreach (var ch in value)
        {
            if (ch is not (>= '0' and <= '9' or >= 'a' and <= 'f'))
                return false;
        }

        return true;
    }

    private void EnsureRoom()
    {
        if (_inputs.Count + _missingInputs.Count >= MaximumEntries)
            throw new InvalidOperationException("Harness snapshot exceeds the entry limit.");
    }
}
