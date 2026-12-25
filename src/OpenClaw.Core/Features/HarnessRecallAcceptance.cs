using System.Security.Cryptography;
using System.Text;
using OpenClaw.Core.Models;

namespace OpenClaw.Core.Features;

/// <summary>The evaluator attests acceptance without disclosing holdout cases, scores or paths.</summary>
public static class HarnessRecallAcceptance
{
    public static bool Verify(string proposalId, HarnessCandidate candidate, HarnessApplyRequest request, ECDsa verifier)
    {
        if (candidate.Payload.Edits is not [{ Recall: not null }] ||
            request.CandidateDigest != candidate.PayloadDigest || request.BaseSnapshotId != candidate.Payload.BaseSnapshotId ||
            request.EvaluationDigest is not { Length: 64 } || !request.EvaluationDigest.All(char.IsAsciiHexDigitLower) ||
            request.RecallAcceptanceSignature is not { Length: > 0 } encoded || verifier.KeySize != 256)
            return false;
        Span<byte> signature = stackalloc byte[64];
        return Convert.TryFromBase64String(encoded, signature, out var count) && count == signature.Length &&
            verifier.VerifyHash(Hash(proposalId, candidate.EvaluationSpecDigest, request), signature);
    }

    internal static byte[] Hash(string proposalId, string specDigest, HarnessApplyRequest request)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData("openclaw-recall-accepted/v1"u8);
        foreach (var value in new[] { proposalId, specDigest, request.BaseSnapshotId, request.CandidateDigest, request.EvaluationDigest })
            hash.AppendData(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
        return hash.GetHashAndReset();
    }
}
