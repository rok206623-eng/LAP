namespace LAP.Core.Images;

public interface IImageGenerationRepository
{
    Task<ImageGenerationRecord> AddAsync(ImageGenerationRecord record, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<ImageGenerationRecord>> GetRecentAsync(int limit = 50, CancellationToken cancellationToken = default);
    Task<ImageGenerationRecord?> GetAsync(Guid id, CancellationToken cancellationToken = default);
    Task<bool> DeleteAsync(Guid id, CancellationToken cancellationToken = default);
}