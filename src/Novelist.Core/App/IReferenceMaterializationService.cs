using Novelist.Contracts.App;

namespace Novelist.Core.App;

public interface IReferenceMaterializationService
{
    ValueTask<ReferenceChapterSplitProfilePayload> AnalyzeChapterSplitAsync(
        AnalyzeReferenceChapterSplitPayload input,
        CancellationToken cancellationToken);

    ValueTask<ReferenceChapterSplitProfilePayload?> GetLatestChapterSplitProfileAsync(
        GetLatestReferenceChapterSplitProfilePayload input,
        CancellationToken cancellationToken) => ValueTask.FromResult<ReferenceChapterSplitProfilePayload?>(null);

    ValueTask<ReferenceChapterSplitProfilePayload> PreviewChapterSplitAsync(
        PreviewReferenceChapterSplitPayload input,
        CancellationToken cancellationToken);

    ValueTask<ReferenceChapterSplitProfilePayload> ConfirmChapterSplitAsync(
        ConfirmReferenceChapterSplitPayload input,
        CancellationToken cancellationToken);

    ValueTask<ReferenceMaterializationStatusPayload> EnqueueMaterializationAsync(
        EnqueueReferenceMaterializationPayload input,
        CancellationToken cancellationToken);

    ValueTask<ReferenceMaterializationStatusPayload?> GetMaterializationStatusAsync(
        GetReferenceMaterializationStatusPayload input,
        CancellationToken cancellationToken);

    ValueTask<ReferenceMaterializationStatusPayload> RetryMaterializationAsync(
        RetryReferenceMaterializationPayload input,
        CancellationToken cancellationToken);

    ValueTask<ReferenceMaterializationRebatchResultPayload> RebatchMaterializationAsync(
        RebatchReferenceMaterializationPayload input,
        CancellationToken cancellationToken);

    ValueTask<PageResultPayload<ReferenceMaterializationChapterProgressPayload>> ListMaterializationChapterProgressAsync(
        ListReferenceMaterializationChapterProgressPayload input,
        CancellationToken cancellationToken);

    ValueTask<PageResultPayload<ReferenceMaterializationCandidatePayload>> ListMaterializationCandidatesAsync(
        ListReferenceMaterializationCandidatesPayload input,
        CancellationToken cancellationToken);

    ValueTask<ReferenceMaterializationCandidateReviewResultPayload> ReviewMaterializationCandidateAsync(
        ReviewReferenceMaterializationCandidatePayload input,
        CancellationToken cancellationToken);

    ValueTask<PageResultPayload<ReferenceMaterializationMaterialPayload>> ListActiveMaterialsAsync(
        ListActiveReferenceMaterializationMaterialsPayload input,
        CancellationToken cancellationToken);

    ValueTask<IReadOnlyList<ReferenceMaterializationSemanticSearchHitPayload>> SearchActiveMaterialsAsync(
        SearchActiveReferenceMaterializationMaterialsPayload input,
        CancellationToken cancellationToken);
}
