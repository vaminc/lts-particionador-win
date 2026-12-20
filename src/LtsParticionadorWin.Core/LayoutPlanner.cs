namespace LtsParticionadorWin.Core;

public static class LayoutPlanner
{
    public const int DefaultAlignmentBytes = 1024 * 1024;

    public static long AlignUp(long value, long alignment)
    {
        if (alignment <= 0) return value;
        long rem = value % alignment;
        if (rem < 0) rem += alignment;
        return rem == 0 ? value : value + (alignment - rem);
    }

    public static long AlignDown(long value, long alignment)
    {
        if (alignment <= 0) return value;
        long rem = value % alignment;
        if (rem < 0) rem += alignment;
        return value - rem;
    }

    /// <summary>Retorna as lacunas livres (em setores lógicos) entre as partições existentes.</summary>
    public static IReadOnlyList<FreeRegion> ComputeFreeRegions(
        long usableStartLba,
        long usableEndLbaExclusive,
        IEnumerable<(long StartLba, long EndLbaExclusive)> usedRanges)
    {
        var result = new List<FreeRegion>();
        if (usableEndLbaExclusive <= usableStartLba) return result;

        var used = usedRanges
            .Select(r => (Start: Math.Max(r.StartLba, usableStartLba), End: Math.Min(r.EndLbaExclusive, usableEndLbaExclusive)))
            .Where(r => r.End > r.Start)
            .OrderBy(r => r.Start)
            .ToList();

        long cursor = usableStartLba;
        foreach (var range in used)
        {
            if (range.Start > cursor)
                result.Add(new FreeRegion { StartLba = cursor, LengthSectors = range.Start - cursor });
            if (range.End > cursor) cursor = range.End;
        }
        if (cursor < usableEndLbaExclusive)
            result.Add(new FreeRegion { StartLba = cursor, LengthSectors = usableEndLbaExclusive - cursor });
        return result;
    }

    /// <summary>
    /// Alinha uma lacuna livre para 1 MiB e retorna a região utilizável para novas partições.
    /// Lacunas que não comportam pelo menos um bloco alinhado de 1 MiB são ignoradas.
    /// </summary>
    public static AllocatableRegion? GetAllocatableRegion(FreeRegion freeRegion, int sectorSize, int alignmentBytes = DefaultAlignmentBytes)
    {
        long alignSectors = Math.Max(1, alignmentBytes / Math.Max(1, sectorSize));
        long start = AlignUp(freeRegion.StartLba, alignSectors);
        long end = AlignDown(freeRegion.EndLba, alignSectors);
        long maxSectors = end - start;
        if (maxSectors < alignSectors) return null;
        return new AllocatableRegion { StartLba = start, MaxSectors = maxSectors };
    }

    public static IReadOnlyList<AllocatableRegion> GetAllocatableRegions(
        IReadOnlyList<FreeRegion> freeRegions,
        int sectorSize,
        int alignmentBytes = DefaultAlignmentBytes)
    {
        var list = new List<AllocatableRegion>();
        foreach (var free in freeRegions)
        {
            var region = GetAllocatableRegion(free, sectorSize, alignmentBytes);
            if (region is not null && region.MaxSectors > 0) list.Add(region);
        }
        return list;
    }

    public static AllocatableRegion? ChooseCreateRegion(DiskInfo disk, long? preferredFreeRegionStartLba)
    {
        var candidates = disk.FreeRegions
            .Select(f => (Free: f, Region: GetAllocatableRegion(f, disk.SectorSize)))
            .Where(x => x.Region is not null)
            .ToList();

        if (preferredFreeRegionStartLba is long preferred)
        {
            var match = candidates.FirstOrDefault(x => x.Free.StartLba == preferred);
            if (match.Region is not null) return match.Region;
            // Também aceita o início já alinhado da região.
            match = candidates.FirstOrDefault(x => x.Region!.StartLba == preferred);
            if (match.Region is not null) return match.Region;
            return null;
        }

        return candidates
            .OrderByDescending(x => x.Region!.MaxSectors)
            .ThenBy(x => x.Free.StartLba)
            .Select(x => x.Region)
            .FirstOrDefault();
    }

    public static FreeRegion? FindAdjacentFreeRegion(PartitionInfo partition, IReadOnlyList<FreeRegion> freeRegions)
    {
        return freeRegions.FirstOrDefault(f => f.StartLba == partition.EndLba);
    }

    /// <summary>
    /// Calcula o fim máximo (exclusivo) para estender uma partição: fim da lacuna adjacente,
    /// alinhado para baixo em 1 MiB quando possível.
    /// </summary>
    public static long ComputeMaxExtendEnd(long partitionEndLba, long gapEndLba, int sectorSize, int alignmentBytes = DefaultAlignmentBytes)
    {
        long alignSectors = Math.Max(1, alignmentBytes / Math.Max(1, sectorSize));
        long aligned = AlignDown(gapEndLba, alignSectors);
        if (aligned > partitionEndLba) return aligned;
        return gapEndLba;
    }

    /// <summary>Calcula novo comprimento (setores) de uma partição ao estender por um tamanho em bytes.</summary>
    public static long PlanExtendLength(long startLba, long currentLengthSectors, long gapEndLba, long? requestedBytes, int sectorSize, int alignmentBytes = DefaultAlignmentBytes)
    {
        if (sectorSize <= 0) throw new PartitionException("Tamanho de setor inválido.");
        long partEnd = startLba + currentLengthSectors;
        long maxEnd = ComputeMaxExtendEnd(partEnd, gapEndLba, sectorSize, alignmentBytes);
        if (maxEnd <= partEnd)
            throw new PartitionException("Não há espaço livre suficiente imediatamente após esta partição.");

        long alignSectors = Math.Max(1, alignmentBytes / sectorSize);
        long targetEnd;
        if (requestedBytes is null)
        {
            targetEnd = maxEnd;
        }
        else
        {
            if (requestedBytes <= 0) throw new PartitionException("Informe um tamanho maior que zero.");
            long deltaSectors = (requestedBytes.Value + sectorSize - 1) / sectorSize;
            long rawEnd = partEnd + deltaSectors;
            if (rawEnd > maxEnd)
            {
                long maxBytes = (maxEnd - partEnd) * sectorSize;
                throw new PartitionException(
                    $"Não é possível estender em {SizeUtil.FormatBytes(requestedBytes.Value)}: o máximo disponível adjacente é {SizeUtil.FormatBytes(maxBytes)}.");
            }
            targetEnd = AlignDown(rawEnd, alignSectors);
            if (targetEnd <= partEnd) targetEnd = rawEnd;
            if (targetEnd > maxEnd) targetEnd = maxEnd;
        }

        long newLength = targetEnd - startLba;
        if (newLength <= currentLengthSectors)
            throw new PartitionException("O novo tamanho deve ser maior que o tamanho atual da partição.");
        return newLength;
    }

    /// <summary>Calcula o novo comprimento (setores) ao encolher, mantendo o fim alinhado em 1 MiB.</summary>
    public static long PlanShrinkLength(long startLba, long currentLengthSectors, ShrinkOptions options, int sectorSize, int alignmentBytes = DefaultAlignmentBytes)
    {
        if (sectorSize <= 0) throw new PartitionException("Tamanho de setor inválido.");
        if (options.ByBytes is null && options.ToBytes is null)
            throw new PartitionException("Informe quanto encolher (--by) ou o novo tamanho (--to).");
        if (options.ByBytes is not null && options.ToBytes is not null)
            throw new PartitionException("Informe apenas uma opção: quanto encolher (--by) ou o novo tamanho (--to).");

        long alignSectors = Math.Max(1, alignmentBytes / sectorSize);
        long currentEnd = startLba + currentLengthSectors;
        long targetEnd;
        if (options.ByBytes is long byBytes)
        {
            if (byBytes <= 0) throw new PartitionException("Informe um tamanho de redução maior que zero.");
            long deltaSectors = (byBytes + sectorSize - 1) / sectorSize;
            targetEnd = AlignDown(currentEnd - deltaSectors, alignSectors);
            if (targetEnd >= currentEnd) targetEnd = currentEnd - deltaSectors;
        }
        else
        {
            long toBytes = options.ToBytes!.Value;
            if (toBytes <= 0) throw new PartitionException("Informe um novo tamanho maior que zero.");
            long totalSectors = (toBytes + sectorSize - 1) / sectorSize;
            targetEnd = AlignDown(startLba + totalSectors, alignSectors);
            if (targetEnd <= startLba) targetEnd = startLba + totalSectors;
        }

        long newLength = targetEnd - startLba;
        if (newLength <= 0 || newLength >= currentLengthSectors)
            throw new PartitionException("O novo tamanho deve ser menor que o tamanho atual da partição e maior que zero.");
        return newLength;
    }

    /// <summary>Primeira letra de unidade livre (D:..Z:), considerando a máscara de GetLogicalDrives.</summary>
    public static char? FirstFreeDriveLetter(uint logicalDrivesMask, IEnumerable<string>? reservedLetters = null)
    {
        var used = new HashSet<char>();
        for (int i = 0; i < 26; i++)
        {
            if ((logicalDrivesMask & (1u << i)) != 0) used.Add((char)('A' + i));
        }
        if (reservedLetters is not null)
        {
            foreach (string s in reservedLetters)
                if (!string.IsNullOrEmpty(s)) used.Add(char.ToUpperInvariant(s[0]));
        }
        for (char c = 'E'; c <= 'Z'; c++)
            if (!used.Contains(c)) return c;
        for (char c = 'D'; c <= 'D'; c++)
            if (!used.Contains(c)) return c;
        return null;
    }
}
