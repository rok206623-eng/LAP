namespace LAP.Models.Catalog;

public interface IModelCatalog
{
    Task<IReadOnlyList<ModelDescriptor>> ScanAsync(
        string directory,
        CancellationToken cancellationToken = default
    );
}