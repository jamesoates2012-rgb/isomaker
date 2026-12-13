using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;

namespace ISOCreator;

/// <summary>Progress report: Percent is 0-100 for the whole job, or -1 while the amount of work is unknown.</summary>
internal readonly record struct IsoProgress(string Status, int Percent);

/// <summary>Builds ISO images with IMAPI2, the disc-image engine built into Windows.</summary>
internal static class IsoBuilder
{
    private const int FsIso9660 = 1, FsJoliet = 2, FsUdf = 4;
    private const int MediaTypeDisk = 12;                  // IMAPI_MEDIA_TYPE_DISK: no disc size limit
    private const long Iso9660MaxFileSize = uint.MaxValue; // ISO9660 can't hold files of 4 GB or more
    private const int MaxVolumeLabelLength = 16;

    // Share of the progress bar given to adding files; the rest is writing the ISO.
    private const int AddingPercent = 10;

    /// <summary>A file or folder to put in the image. SourceFile is null for folders.</summary>
    private sealed record Entry(string IsoPath, string? SourceFile, long Size);

    public static void Build(IReadOnlyList<string> paths, string volumeLabel, string outputPath,
        IProgress<IsoProgress> progress, CancellationToken ct)
    {
        Type type = Type.GetTypeFromProgID("IMAPI2FS.MsftFileSystemImage")
            ?? throw new InvalidOperationException("The Windows disc image component (IMAPI2) is not available.");

        object? fsiObj = null, rootObj = null, resultObj = null;
        IStream? image = null;
        bool writing = false;

        try
        {
            progress.Report(new("Scanning files…", -1));
            List<Entry> entries = Collect(paths, ct);
            int fileCount = entries.Count(e => e.SourceFile != null);
            bool hasHugeFile = entries.Any(e => e.Size > Iso9660MaxFileSize);

            fsiObj = Activator.CreateInstance(type)!;
            dynamic fsi = fsiObj;
            fsi.ChooseImageDefaultsForMediaType(MediaTypeDisk);
            // Files of 4 GB or more only fit in UDF, so drop ISO9660/Joliet in that case.
            fsi.FileSystemsToCreate = hasHugeFile ? FsUdf : FsIso9660 | FsJoliet | FsUdf;
            fsi.FreeMediaBlocks = 0; // 0 = no size limit
            fsi.VolumeName = volumeLabel;

            rootObj = fsi.Root;
            dynamic root = rootObj;

            // Adding entries one by one is far faster than IMAPI's own AddTree,
            // and lets us report real progress.
            int added = 0, lastPercent = -1;
            foreach (Entry entry in entries)
            {
                ct.ThrowIfCancellationRequested();
                if (entry.SourceFile == null)
                {
                    root.AddDirectory(entry.IsoPath);
                    continue;
                }

                IStream stream = OpenFileStream(entry.SourceFile);
                try
                {
                    root.AddFile(entry.IsoPath, stream);
                }
                finally
                {
                    Marshal.ReleaseComObject(stream); // IMAPI keeps its own reference
                }

                added++;
                int percent = fileCount == 0 ? AddingPercent : added * AddingPercent / fileCount;
                if (percent != lastPercent || added == fileCount || added % 250 == 0)
                {
                    lastPercent = percent;
                    progress.Report(new($"Adding files… {added:N0} of {fileCount:N0}", percent));
                }
            }

            ct.ThrowIfCancellationRequested();
            progress.Report(new("Preparing image…", AddingPercent));
            resultObj = fsi.CreateResultImage();
            dynamic result = resultObj;
            long totalBytes = (long)(int)result.TotalBlocks * (int)result.BlockSize;
            image = (IStream)result.ImageStream;

            writing = true;
            WriteImage(image, outputPath, totalBytes, progress, ct);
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
            Release(rootObj);
            Release(fsiObj);
        }
    }

    /// <summary>Lists everything to add, folders before their contents.</summary>
    private static List<Entry> Collect(IReadOnlyList<string> paths, CancellationToken ct)
    {
        var entries = new List<Entry>();
        foreach (string path in paths)
        {
            string name = Path.GetFileName(path);
            if (Directory.Exists(path))
            {
                entries.Add(new(name, null, 0));
                CollectFolder(new DirectoryInfo(path), name, entries, ct);
            }
            else
            {
                entries.Add(new(name, path, new FileInfo(path).Length));
            }
        }
        return entries;
    }

    private static void CollectFolder(DirectoryInfo folder, string isoFolder, List<Entry> entries, CancellationToken ct)
    {
        // Include hidden and system files, as copying the folder would.
        var options = new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false };
        foreach (FileSystemInfo info in folder.EnumerateFileSystemInfos("*", options))
        {
            ct.ThrowIfCancellationRequested();
            string isoPath = isoFolder + "\\" + info.Name;
            if (info is DirectoryInfo sub)
            {
                // Skip junctions and folder links: they can point back up the tree and loop forever.
                if (sub.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                entries.Add(new(isoPath, null, 0));
                CollectFolder(sub, isoPath, entries, ct);
            }
            else if (info is FileInfo file)
            {
                entries.Add(new(isoPath, file.FullName, file.Length));
            }
        }
    }

    /// <summary>
    /// Copies the image to disk. One thread pulls data from IMAPI (which reads the source files)
    /// while another writes to the ISO, so reading and writing overlap.
    /// </summary>
    private static void WriteImage(IStream image, string outputPath, long totalBytes,
        IProgress<IsoProgress> progress, CancellationToken ct)
    {
        const int BufferSize = 4 << 20, BufferCount = 4;

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        CancellationToken token = linked.Token;
        using var freeBuffers = new BlockingCollection<byte[]>(BufferCount);
        using var fullBuffers = new BlockingCollection<(byte[] Buffer, int Length)>(BufferCount);
        for (int i = 0; i < BufferCount; i++) freeBuffers.Add(new byte[BufferSize]);

        using var output = new FileStream(outputPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
            bufferSize: 0, FileOptions.SequentialScan);

        var writer = Task.Run(() =>
        {
            try
            {
                long written = 0;
                int lastPercent = -1;
                var clock = Stopwatch.StartNew();
                foreach (var (buffer, length) in fullBuffers.GetConsumingEnumerable(token))
                {
                    output.Write(buffer, 0, length);
                    freeBuffers.Add(buffer, token);
                    written += length;

                    int percent = totalBytes > 0
                        ? AddingPercent + (int)Math.Min(100 - AddingPercent, written * (100 - AddingPercent) / totalBytes)
                        : -1;
                    if (percent != lastPercent)
                    {
                        lastPercent = percent;
                        progress.Report(new(WritingStatus(written, totalBytes, clock.Elapsed), percent));
                    }
                }
            }
            catch
            {
                linked.Cancel(); // stop the reader too
                throw;
            }
        }, token);

        Exception? readError = null;
        IntPtr bytesReadPtr = Marshal.AllocHGlobal(sizeof(int));
        try
        {
            while (true)
            {
                byte[] buffer = freeBuffers.Take(token);
                image.Read(buffer, buffer.Length, bytesReadPtr);
                int read = Marshal.ReadInt32(bytesReadPtr);
                if (read <= 0) break;
                fullBuffers.Add((buffer, read), token);
            }
        }
        catch (Exception ex)
        {
            readError = ex;
            linked.Cancel();
        }
        finally
        {
            Marshal.FreeHGlobal(bytesReadPtr);
            fullBuffers.CompleteAdding();
        }

        try
        {
            writer.GetAwaiter().GetResult(); // a write error (e.g. disk full) wins over the reader's cancellation
        }
        catch (OperationCanceledException) when (readError != null)
        {
        }
        if (readError != null) ExceptionDispatchInfo.Throw(readError);
    }

    private static string WritingStatus(long written, long total, TimeSpan elapsed)
    {
        string text = $"Writing ISO… {FormatSize(written)} of {FormatSize(total)}";
        if (written > 0 && elapsed.TotalSeconds >= 2)
        {
            double secondsLeft = elapsed.TotalSeconds * (total - written) / written;
            text += secondsLeft < 60
                ? $"  ·  about {Math.Max(1, (int)Math.Ceiling(secondsLeft))} s left"
                : $"  ·  about {(int)Math.Ceiling(secondsLeft / 60)} min left";
        }
        return text;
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

    private static IStream OpenFileStream(string path)
    {
        try
        {
            return SHCreateStreamOnFileEx(path, StgmRead | StgmShareDenyWrite, FileAttributeNormal, false, IntPtr.Zero);
        }
        catch (Exception ex)
        {
            throw new IOException($"Couldn't open \"{path}\": {ex.Message}", ex);
        }
    }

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
