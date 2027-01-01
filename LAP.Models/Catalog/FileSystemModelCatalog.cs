namespace LAP.Models.Catalog;

public sealed class FileSystemModelCatalog : IModelCatalog
{
    public async Task<IReadOnlyList<ModelDescriptor>> ScanAsync(
        string directory,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);

        if (!Directory.Exists(directory))
        {
            return Array.Empty<ModelDescriptor>();
        }

        return await Task.Run<IReadOnlyList<ModelDescriptor>>(() =>
        {
            var models = new List<ModelDescriptor>();

            foreach (string file in Directory.EnumerateFiles(
                directory,
                "*",
                SearchOption.AllDirectories))
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (!string.Equals(
                    Path.GetExtension(file),
                    ".gguf",
                    StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var fileInfo = new FileInfo(file);

                models.Add(new ModelDescriptor(
                    Path.GetFileNameWithoutExtension(file),
                    fileInfo.FullName,
                    ModelFormat.GGUF,
                    fileInfo.Length,
                    fileInfo.LastWriteTime
                ));
            }

            return models;
        }, cancellationToken);
    }
}