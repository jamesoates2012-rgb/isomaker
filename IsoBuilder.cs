using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;

namespace ISOCreator;

/// <summary>Progress report: Percent is 0-100, or -1 when the amount of work is unknown.</summary>
internal readonly record struct IsoProgress(string Status, int Percent);

/// <summary>Builds ISO images with IMAPI2, the disc-image engine built into Windows.</summary>
internal static class IsoBuilder
{
    private const int FsIso9660 = 1, FsJoliet = 2, FsUdf = 4;
    private const int MediaTypeDisk = 12;              // IMAPI_MEDIA_TYPE_DISK: no disc size limit
    private const long Iso9660MaxFileSize = uint.MaxValue; // ISO9660 can't hold files of 4 GB or more
    private const int MaxVolumeLabelLength = 16;

    public static void Build(IReadOnlyList<string> paths, string volumeLabel, string outputPath,
        IProgress<IsoProgress> progress, CancellationToken ct)
    {
        Type type = Type.GetTypeFromProgID("IMAPI2FS.MsftFileSystemImage")
            ?? throw new InvalidOperationException("The Windows disc image component (IMAPI2) is not available.");

        object? fsiObj = null, rootObj = null, resultObj = null;
        IStream? image = null;
        var fileStreams = new List<IStream>();
        bool writing = false;

        try
        {
            progress.Report(new("Checking files…", -1));
            bool hasHugeFile = paths.Any(ContainsHugeFile);

            fsiObj = Activator.CreateInstance(type)!;
            dynamic fsi = fsiObj;
            fsi.ChooseImageDefaultsForMediaType(MediaTypeDisk);
            // Files of 4 GB or more only fit in UDF, so drop ISO9660/Joliet in that case.
            fsi.FileSystemsToCreate = hasHugeFile ? FsUdf : FsIso9660 | FsJoliet | FsUdf;
            fsi.FreeMediaBlocks = 0; // 0 = no size limit
            fsi.VolumeName = volumeLabel;

            rootObj = fsi.Root;
            dynamic root = rootObj;

            foreach (string path in paths)
            {
                ct.ThrowIfCancellationRequested();
                string name = Path.GetFileName(path);
                progress.Report(new($"Adding {name}…", -1));

                if (Directory.Exists(path))
                {
                    root.AddTree(path, true);
                }
                else
                {
                    IStream stream = OpenFileStream(path);
                    fileStreams.Add(stream);
                    root.AddFile(name, stream);
                }
            }

            ct.ThrowIfCancellationRequested();
            progress.Report(new("Preparing image…", -1));
            resultObj = fsi.CreateResultImage();
            dynamic result = resultObj;
            long totalBytes = (long)(int)result.TotalBlocks * (int)result.BlockSize;
            image = (IStream)result.ImageStream;

            writing = true;
            CopyToFile(image, outputPath, totalBytes, progress, ct);
            progress.Report(new("Done", 100));
        }
        catch
        {
            if (writing) TryDelete(outputPath);
            throw;
        }
        finally
        {
            Release(image);
            Release(resultObj);
            foreach (var s in fileStreams) Release(s);
            Release(rootObj);
            Release(fsiObj);
        }
    }

    private static void CopyToFile(IStream image, string outputPath, long totalBytes,
        IProgress<IsoProgress> progress, CancellationToken ct)
    {
        byte[] buffer = new byte[1 << 20];
        IntPtr bytesReadPtr = Marshal.AllocHGlobal(sizeof(int));
        try
        {
            using var output = new FileStream(outputPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 20);
            long written = 0;
            int lastPercent = -1;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                image.Read(buffer, buffer.Length, bytesReadPtr);
                int read = Marshal.ReadInt32(bytesReadPtr);
                if (read <= 0) break;
                output.Write(buffer, 0, read);
                written += read;

                int percent = totalBytes > 0 ? (int)Math.Min(100, written * 100 / totalBytes) : -1;
                if (percent != lastPercent)
                {
                    lastPercent = percent;
                    progress.Report(new($"Writing ISO… {percent}%  ({FormatSize(written)} of {FormatSize(totalBytes)})", percent));
                }
            }
        }
        finally
        {
            Marshal.FreeHGlobal(bytesReadPtr);
        }
    }

    private static bool ContainsHugeFile(string path)
    {
        try
        {
            if (File.Exists(path)) return new FileInfo(path).Length > Iso9660MaxFileSize;
            var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true };
            return new DirectoryInfo(path).EnumerateFiles("*", options).Any(f => f.Length > Iso9660MaxFileSize);
        }
        catch
        {
            return false;
        }
    }

    // --- Names and paths ---------------------------------------------------

    public static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        string clean = new string(name.Where(c => !invalid.Contains(c)).ToArray()).Trim().TrimEnd('.');
        if (clean.EndsWith(".iso", StringComparison.OrdinalIgnoreCase)) clean = clean[..^4].TrimEnd();
        return clean.Length == 0 ? "New ISO" : clean;
    }

    /// <summary>Volume labels are kept to letters, digits and underscores, at most 16 characters.</summary>
    public static string SanitizeVolumeLabel(string name)
    {
        var sb = new StringBuilder();
        foreach (char c in name)
        {
            if (sb.Length == MaxVolumeLabelLength) break;
            if (char.IsAsciiLetterOrDigit(c) || c == '_') sb.Append(c);
            else if (c is ' ' or '-' or '.') sb.Append('_');
        }
        string label = sb.ToString().Trim('_');
        return label.Length == 0 ? "ISO" : label;
    }

    /// <summary>Returns folder\name.iso, or folder\name (1).iso etc. if that already exists.</summary>
    public static string GetUniquePath(string folder, string baseName)
    {
        string path = Path.Combine(folder, baseName + ".iso");
        for (int i = 1; File.Exists(path) || Directory.Exists(path); i++)
            path = Path.Combine(folder, $"{baseName} ({i}).iso");
        return path;
    }

    public static string FormatSize(long bytes)
    {
        string[] units = ["bytes", "KB", "MB", "GB", "TB"];
        double size = bytes;
        int unit = 0;
        while (size >= 1024 && unit < units.Length - 1) { size /= 1024; unit++; }
        return unit == 0 ? $"{bytes} bytes" : $"{size:0.#} {units[unit]}";
    }

    // --- Interop helpers ---------------------------------------------------

    private const uint StgmRead = 0x0, StgmShareDenyWrite = 0x20, FileAttributeNormal = 0x80;

    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
    private static extern IStream SHCreateStreamOnFileEx(string pszFile, uint grfMode, uint dwAttributes,
        [MarshalAs(UnmanagedType.Bool)] bool fCreate, IntPtr pstmTemplate);

    private static IStream OpenFileStream(string path) =>
        SHCreateStreamOnFileEx(path, StgmRead | StgmShareDenyWrite, FileAttributeNormal, false, IntPtr.Zero);

    private static void Release(object? comObject)
    {
        if (comObject != null && Marshal.IsComObject(comObject))
            Marshal.FinalReleaseComObject(comObject);
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch { /* best effort */ }
    }
}
