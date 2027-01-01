
using System.Globalization;

namespace LAP.Models.Catalog;

public sealed record ModelDescriptor(
    string Name,
    string FilePath,
    ModelFormat Format,
    long FileSizeBytes,
    DateTime LastModified)
{
    public string FormattedSize
    {
        get
        {
            double size = FileSizeBytes;

            if (size >= 1024d * 1024 * 1024)
                return (size / (1024d * 1024 * 1024))
                    .ToString("0.##", CultureInfo.CurrentCulture) + " ГБ";

            if (size >= 1024d * 1024)
                return (size / (1024d * 1024))
                    .ToString("0.##", CultureInfo.CurrentCulture) + " МБ";

            if (size >= 1024)
                return (size / 1024)
                    .ToString("0.##", CultureInfo.CurrentCulture) + " КБ";

            return $"{FileSizeBytes} байт";
        }
    }
}
