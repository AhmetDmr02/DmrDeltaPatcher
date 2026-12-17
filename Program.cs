using DeltaQ.BsDiff;
using DeltaQ.SuffixSorting;
using DeltaQ.SuffixSorting.LibDivSufSort;
using Microsoft.Win32.SafeHandles;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

public static class Program
{
    private const long LargeFileThreshold = 50 * 1024 * 1024;
    private const long MaxGapDiffSize = 32 * 1024 * 1024;
    private const double DeltaSavingsThreshold = 0.85;

    private static readonly HashSet<string> PrecompressedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".delta", ".zip", ".gz", ".zst", ".7z", ".bz2", ".xz",
        ".ogg", ".mp3", ".mp4", ".webm", ".png", ".jpg", ".jpeg", ".webp"
    };

    public static void Main(string[] args)
    {
        string patchZoneDir = Path.Combine(AppContext.BaseDirectory, "PatchZone");
        string outPatchDir = Path.Combine(AppContext.BaseDirectory, "OutPatch");

        if (!Directory.Exists(patchZoneDir)) Directory.CreateDirectory(patchZoneDir);
        if (!Directory.Exists(outPatchDir)) Directory.CreateDirectory(outPatchDir);

        while (true)
        {
            Console.WriteLine("== DMR PATCH CREATOR ==");
            Console.WriteLine("1. Create Patch (Supports .zip OR raw directory paths)");
            Console.WriteLine("2. Generate Baseline Hash Copy");
            Console.WriteLine("3. Exit");
            Console.Write("\nSelect Mode: ");

            string choice = (Console.ReadLine() ?? "").Trim();
            if (choice == "3") break;

            if (choice == "1")
            {
                Console.WriteLine("Enter Baseline Name (e.g., baseline.zip OR folder name):");
                string baseLineInput = Path.Combine(patchZoneDir, (Console.ReadLine() ?? "").Trim());

                Console.WriteLine("Enter Updated Name (e.g., updated.zip OR folder name):");
                string updatedInput = Path.Combine(patchZoneDir, (Console.ReadLine() ?? "").Trim());

                if ((!File.Exists(baseLineInput) && !Directory.Exists(baseLineInput)) ||
                    (!File.Exists(updatedInput) && !Directory.Exists(updatedInput)))
                {
                    Console.WriteLine("Inputs missing! Make sure they exist in PatchZone. Press any key...");
                    Console.ReadKey();
                    continue;
                }

                CreateSmartPatch(baseLineInput, updatedInput);
                Console.WriteLine("Press any key to continue...");
                Console.ReadKey();
            }
            else if (choice == "2")
            {
                Console.WriteLine("Enter Baseline File Name (must be inside PatchZone):");
                string baseLinePath = Path.Combine(patchZoneDir, (Console.ReadLine() ?? "").Trim());
                if (File.Exists(baseLinePath))
                {
                    CreateHashNamedBaseline(baseLinePath);
                    Console.WriteLine("Press any key to continue...");
                    Console.ReadKey();
                }
                else
                {
                    Console.WriteLine("File not found! Press any key...");
                    Console.ReadKey();
                }
            }
        }
    }

    public static void CreateSmartPatch(string baselineInput, string updatedInput)
    {
        string tempDir = Path.Combine(AppContext.BaseDirectory, "TempProcessing");
        string patchBuildDir = Path.Combine(tempDir, "PatchContainer");

        if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        Directory.CreateDirectory(tempDir);
        Directory.CreateDirectory(patchBuildDir);

        bool oldIsDir = Directory.Exists(baselineInput);
        bool newIsDir = Directory.Exists(updatedInput);

        string oldExtract = oldIsDir ? baselineInput : Path.Combine(tempDir, "Old");
        string newExtract = newIsDir ? updatedInput : Path.Combine(tempDir, "New");

        Console.WriteLine("Preparing inputs for file-by-file comparison...");
        if (!oldIsDir) { Directory.CreateDirectory(oldExtract); ZipFile.ExtractToDirectory(baselineInput, oldExtract); }
        if (!newIsDir) { Directory.CreateDirectory(newExtract); ZipFile.ExtractToDirectory(updatedInput, newExtract); }

        List<string> deletions = new List<string>();
        var oldFiles = Directory.GetFiles(oldExtract, "*.*", SearchOption.AllDirectories);
        var newFiles = Directory.GetFiles(newExtract, "*.*", SearchOption.AllDirectories);

        var oldRelativePaths = oldFiles.Select(f => Path.GetRelativePath(oldExtract, f)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var newRelativePaths = newFiles.Select(f => Path.GetRelativePath(newExtract, f)).ToHashSet(StringComparer.OrdinalIgnoreCase);

        var suffixSorter = new LibDivSufSort();

        foreach (string newRelPath in newRelativePaths)
        {
            string newFilePath = Path.Combine(newExtract, newRelPath);
            string oldFilePath = Path.Combine(oldExtract, newRelPath);
            string patchDestPath = Path.Combine(patchBuildDir, newRelPath);

            Directory.CreateDirectory(Path.GetDirectoryName(patchDestPath)!);

            if (oldRelativePaths.Contains(newRelPath))
            {
                string oldSha = GetFileSHA256(oldFilePath);
                string newSha = GetFileSHA256(newFilePath);

                if (oldSha != newSha)
                {
                    long oldSize = new FileInfo(oldFilePath).Length;
                    long newSize = new FileInfo(newFilePath).Length;

                    if (oldSize > LargeFileThreshold || newSize > LargeFileThreshold)
                    {
                        Console.WriteLine($"[LARGE FILE] Applying FastCDC + Anchor-Gap to {newRelPath}...");
                        ProcessLargeFileDelta(oldFilePath, newFilePath, newSha, patchDestPath, patchBuildDir);
                    }
                    else
                    {
                        Console.WriteLine($"[MODIFIED] Diffing {newRelPath}...");
                        byte[] oldBytes = File.ReadAllBytes(oldFilePath);
                        byte[] newBytes = File.ReadAllBytes(newFilePath);

                        using var deltaMs = new MemoryStream();
                        DeltaQ.BsDiff.Diff.Create(oldBytes, newBytes, deltaMs, suffixSorter);

                        long rawCompressedSize = MeasureDeflateSize(newBytes);
                        if (deltaMs.Length < rawCompressedSize * DeltaSavingsThreshold)
                        {
                            deltaMs.Position = 0;
                            using var outStream = File.Create(patchDestPath + ".delta");
                            deltaMs.CopyTo(outStream);
                        }
                        else
                        {
                            File.Copy(newFilePath, patchDestPath, true);
                        }
                    }
                }
            }
            else
            {
                Console.WriteLine($"[ADDED] {newRelPath}");
                File.Copy(newFilePath, patchDestPath, true);
            }
        }

        foreach (string oldRelPath in oldRelativePaths)
        {
            if (!newRelativePaths.Contains(oldRelPath))
            {
                Console.WriteLine($"[DELETED] {oldRelPath}");
                deletions.Add(oldRelPath);
            }
        }

        if (deletions.Count > 0) File.WriteAllLines(Path.Combine(patchBuildDir, "dmr_deletions.txt"), deletions);

        Console.WriteLine("\nPackaging deterministic smart patch container...");
        string tempPatchZip = Path.Combine(tempDir, "temp_patch.zip");
        if (File.Exists(tempPatchZip)) File.Delete(tempPatchZip);

        using (var zipStream = new FileStream(tempPatchZip, FileMode.Create))
        using (var archive = new ZipArchive(zipStream, ZipArchiveMode.Create))
        {
            var allFiles = Directory.GetFiles(patchBuildDir, "*.*", SearchOption.AllDirectories)
                                    .OrderBy(f => f, StringComparer.Ordinal)
                                    .ToList();

            DateTime frozenTime = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

            foreach (string file in allFiles)
            {
                string relPath = Path.GetRelativePath(patchBuildDir, file).Replace("\\", "/");
                var level = PrecompressedExtensions.Contains(Path.GetExtension(file))
                    ? CompressionLevel.NoCompression
                    : CompressionLevel.Optimal;

                var entry = archive.CreateEntry(relPath, level);
                entry.LastWriteTime = frozenTime;

                using (var entryStream = entry.Open())
                using (var fs = File.OpenRead(file))
                {
                    fs.CopyTo(entryStream);
                }
            }
        }

        string patchHash = GetFileSHA256(tempPatchZip);
        string finalPatchPath = Path.Combine(AppContext.BaseDirectory, "OutPatch", patchHash + ".patch");

        if (File.Exists(finalPatchPath)) File.Delete(finalPatchPath);
        File.Move(tempPatchZip, finalPatchPath);

        if (!oldIsDir && Directory.Exists(oldExtract)) Directory.Delete(oldExtract, true);
        if (!newIsDir && Directory.Exists(newExtract)) Directory.Delete(newExtract, true);
        Directory.Delete(tempDir, true);

        Console.WriteLine($"\nSmart Patch generated completely: {patchHash}.patch");
    }

    private static void ProcessLargeFileDelta(string oldFilePath, string newFilePath, string newFileSha256, string patchDestPath, string patchBuildDir)
    {
        long oldFileLength = new FileInfo(oldFilePath).Length;
        long newFileLength = new FileInfo(newFilePath).Length;

        var oldChunks = FastCdcChunker.ChunkFile(oldFilePath);
        var newChunks = FastCdcChunker.ChunkFile(newFilePath);

        var oldChunksByHash = new Dictionary<string, List<ChunkInfo>>(oldChunks.Count, StringComparer.Ordinal);
        foreach (var chunk in oldChunks)
        {
            if (!oldChunksByHash.TryGetValue(chunk.Sha256, out var list))
            {
                list = new List<ChunkInfo>(1);
                oldChunksByHash[chunk.Sha256] = list;
            }
            list.Add(chunk);
        }

        var matchedOld = new ChunkInfo?[newChunks.Count];
        long lastMatchedOldEnd = 0;

        for (int i = 0; i < newChunks.Count; i++)
        {
            if (oldChunksByHash.TryGetValue(newChunks[i].Sha256, out var candidates))
            {
                ChunkInfo best = SelectBestCandidate(candidates, lastMatchedOldEnd);
                matchedOld[i] = best;
                lastMatchedOldEnd = best.Offset + best.Length;
            }
        }

        var orderedItems = new List<PlanItem>();
        var gaps = new List<GapTask>();
        int nextGapId = 0;

        for (int i = 0; i < newChunks.Count; i++)
        {
            if (matchedOld[i] != null)
            {
                var oldChunk = matchedOld[i]!;
                orderedItems.Add(new PlanItem
                {
                    Step = new LargeFileRecipeStep
                    {
                        Action = "Keep",
                        SourceOffset = oldChunk.Offset,
                        SourceLength = oldChunk.Length
                    }
                });
            }
            else
            {
                int runStart = i;
                while (i + 1 < newChunks.Count && matchedOld[i + 1] == null) i++;
                int runEnd = i;

                long newGapStart = newChunks[runStart].Offset;
                long newGapLength = (newChunks[runEnd].Offset + newChunks[runEnd].Length) - newGapStart;

                ChunkInfo? prevAnchor = runStart > 0 ? matchedOld[runStart - 1] : null;
                ChunkInfo? nextAnchor = runEnd + 1 < newChunks.Count ? matchedOld[runEnd + 1] : null;

                long oldGapStart = prevAnchor != null ? prevAnchor.Offset + prevAnchor.Length : 0;
                long oldGapEnd = nextAnchor != null ? nextAnchor.Offset : oldFileLength;
                long oldGapLength = oldGapEnd > oldGapStart ? oldGapEnd - oldGapStart : 0;

                var gap = new GapTask
                {
                    Id = nextGapId++,
                    NewOffset = newGapStart,
                    NewLength = newGapLength,
                    OldOffset = oldGapStart,
                    OldLength = oldGapLength
                };

                gaps.Add(gap);
                orderedItems.Add(new PlanItem { Gap = gap });
            }
        }

        string relPathInPatch = Path.GetRelativePath(patchBuildDir, patchDestPath).Replace("\\", "/");
        int totalGaps = gaps.Count;
        int completedGaps = 0;

        if (totalGaps > 0)
        {
            Console.WriteLine($"Processing {totalGaps} unmatched gap(s) for {Path.GetFileName(newFilePath)}...");

            using var oldHandle = File.OpenHandle(oldFilePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var newHandle = File.OpenHandle(newFilePath, FileMode.Open, FileAccess.Read, FileShare.Read);

            Parallel.ForEach(gaps, new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount }, gap =>
            {
                bool canDiff = gap.OldLength > 0 && gap.OldLength <= MaxGapDiffSize && gap.NewLength <= MaxGapDiffSize;
                bool wroteDelta = false;

                if (canDiff)
                {
                    byte[] oldBytes = ReadExact(oldHandle, gap.OldOffset, (int)gap.OldLength);
                    byte[] newBytes = ReadExact(newHandle, gap.NewOffset, (int)gap.NewLength);

                    var localSorter = new LibDivSufSort();
                    using var deltaMs = new MemoryStream();
                    DeltaQ.BsDiff.Diff.Create(oldBytes, newBytes, deltaMs, localSorter);

                    long compressedRawSize = MeasureDeflateSize(newBytes);
                    if (deltaMs.Length < compressedRawSize * DeltaSavingsThreshold)
                    {
                        string deltaRelName = relPathInPatch + $".gap_{gap.Id}.delta";
                        string deltaPath = patchDestPath + $".gap_{gap.Id}.delta";

                        deltaMs.Position = 0;
                        using var outStream = File.Create(deltaPath);
                        deltaMs.CopyTo(outStream);

                        gap.ResultStep = new LargeFileRecipeStep
                        {
                            Action = "Patch",
                            SourceOffset = gap.OldOffset,
                            SourceLength = gap.OldLength,
                            DeltaFileName = deltaRelName
                        };
                        wroteDelta = true;
                    }
                    else
                    {
                        string rawRelName = relPathInPatch + $".gap_{gap.Id}.raw";
                        File.WriteAllBytes(patchDestPath + $".gap_{gap.Id}.raw", newBytes);
                        gap.ResultStep = new LargeFileRecipeStep
                        {
                            Action = "New",
                            DeltaFileName = rawRelName
                        };
                        wroteDelta = true;
                    }
                }

                if (!wroteDelta)
                {
                    string rawRelName = relPathInPatch + $".gap_{gap.Id}.raw";
                    string rawPath = patchDestPath + $".gap_{gap.Id}.raw";
                    CopyRangeToFile(newHandle, gap.NewOffset, gap.NewLength, rawPath);

                    gap.ResultStep = new LargeFileRecipeStep
                    {
                        Action = "New",
                        DeltaFileName = rawRelName
                    };
                }

                int current = Interlocked.Increment(ref completedGaps);
                lock (Console.Out)
                {
                    double percent = (double)current / totalGaps * 100;
                    Console.Write($"\r[PROGRESS] {Path.GetFileName(newFilePath)}: {percent:F1}% ({current}/{totalGaps} gaps)");
                }
            });

            Console.WriteLine();
        }

        var mergedSteps = new List<LargeFileRecipeStep>();
        foreach (var item in orderedItems)
        {
            LargeFileRecipeStep step = item.Step ?? item.Gap!.ResultStep!;
            if (mergedSteps.Count > 0 &&
                step.Action == "Keep" &&
                mergedSteps[^1].Action == "Keep" &&
                mergedSteps[^1].SourceOffset + mergedSteps[^1].SourceLength == step.SourceOffset)
            {
                mergedSteps[^1].SourceLength += step.SourceLength;
            }
            else
            {
                mergedSteps.Add(step);
            }
        }

        var largeFileRecipe = new LargeFileRecipe
        {
            ExpectedSha256 = newFileSha256,
            ExpectedLength = newFileLength,
            Steps = mergedSteps
        };

        string recipeJson = JsonSerializer.Serialize(largeFileRecipe, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(patchDestPath + ".cdcrecipe", recipeJson);
    }

    private static ChunkInfo SelectBestCandidate(List<ChunkInfo> candidates, long lastMatchedOldEnd)
    {
        if (candidates.Count == 1) return candidates[0];

        int lo = 0, hi = candidates.Count - 1;
        while (lo < hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            if (candidates[mid].Offset < lastMatchedOldEnd)
                lo = mid + 1;
            else
                hi = mid;
        }

        if (candidates[lo].Offset >= lastMatchedOldEnd)
            return candidates[lo];

        return candidates[^1];
    }

    private static byte[] ReadExact(SafeFileHandle handle, long offset, int length)
    {
        byte[] buffer = new byte[length];
        int totalRead = 0;
        while (totalRead < length)
        {
            int read = RandomAccess.Read(handle, buffer.AsSpan(totalRead), offset + totalRead);
            if (read == 0) throw new EndOfStreamException();
            totalRead += read;
        }
        return buffer;
    }

    private static void CopyRangeToFile(SafeFileHandle handle, long offset, long length, string destPath)
    {
        byte[] buffer = new byte[1024 * 1024];
        long remaining = length;
        long currentOffset = offset;

        using var outStream = File.Create(destPath);
        while (remaining > 0)
        {
            int toRead = (int)Math.Min(buffer.Length, remaining);
            int read = RandomAccess.Read(handle, buffer.AsSpan(0, toRead), currentOffset);
            if (read == 0) throw new EndOfStreamException();
            outStream.Write(buffer, 0, read);
            currentOffset += read;
            remaining -= read;
        }
    }

    private static long MeasureDeflateSize(byte[] data)
    {
        using var countingStream = new CountingStream();
        using (var deflate = new DeflateStream(countingStream, CompressionLevel.Optimal, leaveOpen: true))
        {
            deflate.Write(data, 0, data.Length);
        }
        return countingStream.Length;
    }

    public static void CreateHashNamedBaseline(string baselinePath)
    {
        string hash = GetFileSHA256(baselinePath);
        string ext = Path.GetExtension(baselinePath);
        File.Copy(baselinePath, Path.Combine(AppContext.BaseDirectory, "OutPatch", hash + ext.ToLower()), true);
        Console.WriteLine($"Baseline copied: {hash}{ext.ToLower()}");
    }

    private static string GetFileSHA256(string filePath)
    {
        using var sha256 = SHA256.Create();
        using var fs = File.OpenRead(filePath);
        byte[] hash = sha256.ComputeHash(fs);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private sealed class PlanItem
    {
        public LargeFileRecipeStep? Step;
        public GapTask? Gap;
    }

    private sealed class GapTask
    {
        public int Id;
        public long NewOffset;
        public long NewLength;
        public long OldOffset;
        public long OldLength;
        public LargeFileRecipeStep? ResultStep;
    }

    private sealed class CountingStream : Stream
    {
        private long _length;
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => _length;
        public override long Position { get => _length; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => _length += count;
        public override void Write(ReadOnlySpan<byte> buffer) => _length += buffer.Length;
    }
}

public class ChunkInfo
{
    public int Index { get; set; }
    public long Offset { get; set; }
    public long Length { get; set; }
    public string Sha256 { get; set; } = string.Empty;
}

public class LargeFileRecipe
{
    public string ExpectedSha256 { get; set; } = string.Empty;
    public long ExpectedLength { get; set; } = -1;
    public List<LargeFileRecipeStep> Steps { get; set; } = new();
}

public class LargeFileRecipeStep
{
    public string Action { get; set; } = string.Empty;
    public long SourceOffset { get; set; }
    public long SourceLength { get; set; }
    public string DeltaFileName { get; set; } = string.Empty;
}

public static class FastCdcChunker
{
    private const int MinChunkSize = 16 * 1024;
    private const int AvgChunkSize = 64 * 1024;
    private const int MaxChunkSize = 256 * 1024;
    private const int WindowSize = 64;
    private const ulong MaskS = 0x000F590703530000UL;
    private const ulong MaskL = 0x0003590703530000UL;
    private static readonly ulong[] GearTable = InitializeGearTable();

    private static ulong[] InitializeGearTable()
    {
        var table = new ulong[256];
        var rand = new Random(1337);
        Span<byte> buf = stackalloc byte[8];
        for (int i = 0; i < 256; i++)
        {
            rand.NextBytes(buf);
            table[i] = BitConverter.ToUInt64(buf);
        }
        return table;
    }

    public static List<ChunkInfo> ChunkFile(string filePath)
    {
        var chunks = new List<ChunkInfo>();
        using var fs = File.OpenRead(filePath);

        byte[] buffer = new byte[4 * 1024 * 1024];
        Span<byte> hashBuf = stackalloc byte[32];
        int buffered = 0;
        long fileOffset = 0;
        int chunkIndex = 0;
        bool eof = false;

        while (true)
        {
            if (!eof && buffered < MaxChunkSize)
            {
                int read = fs.Read(buffer, buffered, buffer.Length - buffered);
                if (read == 0)
                    eof = true;
                else
                    buffered += read;
            }

            if (buffered == 0) break;

            int pos = 0;
            while (buffered - pos >= MaxChunkSize || (eof && pos < buffered))
            {
                int available = buffered - pos;
                int sliceLen = Math.Min(available, MaxChunkSize);
                int chunkLen = FindCutPoint(buffer.AsSpan(pos, sliceLen));

                SHA256.HashData(buffer.AsSpan(pos, chunkLen), hashBuf);
                string hash = Convert.ToHexString(hashBuf).ToLowerInvariant();

                chunks.Add(new ChunkInfo
                {
                    Index = chunkIndex++,
                    Offset = fileOffset,
                    Length = chunkLen,
                    Sha256 = hash
                });

                fileOffset += chunkLen;
                pos += chunkLen;
            }

            if (pos > 0)
            {
                int leftover = buffered - pos;
                if (leftover > 0)
                    Buffer.BlockCopy(buffer, pos, buffer, 0, leftover);
                buffered = leftover;
            }
        }

        return chunks;
    }

    private static unsafe int FindCutPoint(ReadOnlySpan<byte> data)
    {
        int n = data.Length;
        if (n <= MinChunkSize) return n;

        int normalSize = Math.Min(AvgChunkSize, n);
        ulong fp = 0;

        fixed (ulong* pGear = GearTable)
        fixed (byte* pData = data)
        {
            int i = MinChunkSize - WindowSize;
            for (; i < MinChunkSize; i++)
            {
                fp = (fp << 1) + pGear[pData[i]];
            }

            for (; i < normalSize; i++)
            {
                fp = (fp << 1) + pGear[pData[i]];
                if ((fp & MaskS) == 0) return i + 1;
            }

            for (; i < n; i++)
            {
                fp = (fp << 1) + pGear[pData[i]];
                if ((fp & MaskL) == 0) return i + 1;
            }
        }

        return n;
    }
}
