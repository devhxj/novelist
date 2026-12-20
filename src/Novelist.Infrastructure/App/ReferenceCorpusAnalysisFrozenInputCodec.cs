using System.Security.Cryptography;
using Novelist.Core.App;

namespace Novelist.Infrastructure.App;

internal static class ReferenceCorpusAnalysisFrozenInputCodec
{
 public static (string Json, string Hash) Serialize<T>(T payload)
 {
 ArgumentNullException.ThrowIfNull(payload);
 var json = SqliteJson.Serialize(payload);
 return (json, SqliteReferenceCorpusAnalysisJobStore.ComputeInputPayloadHash(json));
 }

 public static T Deserialize<T>(string json, string expectedHash)
 {
 ArgumentException.ThrowIfNullOrWhiteSpace(json);
 ArgumentException.ThrowIfNullOrWhiteSpace(expectedHash);
 var actualHash = SqliteReferenceCorpusAnalysisJobStore.ComputeInputPayloadHash(json);
 if (!string.Equals(actualHash, expectedHash, StringComparison.Ordinal))
 {
 throw new ReferenceCorpusAnalysisJobConflictException("analysis_snapshot_corrupt: frozen payload hash does not match.");
 }

 return SqliteJson.Deserialize<T>(json)
 ?? throw new ReferenceCorpusAnalysisJobConflictException("analysis_snapshot_corrupt: frozen payload is empty.");
 }

 public static string ComputeEvidenceSetHash(IReadOnlyList<ReferenceCorpusTechniqueObservationEvidence> observations)
 {
 ArgumentNullException.ThrowIfNull(observations);
 if (observations.Count == 0)
 {
 throw new ArgumentException("Technique evidence set cannot be empty.", nameof(observations));
 }

 var canonical = observations
 .OrderBy(item => item.ObservationId, StringComparer.Ordinal)
 .ToArray();
 var bytes = SqliteJson.SerializeToUtf8Bytes(canonical);
 return Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
 }
}
