using System.Globalization;
using System.Text.RegularExpressions;

namespace LtsParticionadorWin.Core;

public static class SizeUtil
{
    private const long KiB = 1024L;
    private const long MiB = 1024L * 1024L;
    private const long GiB = 1024L * 1024L * 1024L;
    private const long TiB = 1024L * 1024L * 1024L * 1024L;

    private static readonly CultureInfo DisplayCulture = CultureInfo.GetCultureInfo("pt-BR");
    private static readonly Regex SizePattern = new(
        @"^\s*([0-9]+(?:[.,][0-9]+)?)\s*([a-zA-ZçÇãÃ]*)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>Formata bytes em unidades binárias (1 KB = 1024 B), no padrão pt-BR ("137,9 GB").</summary>
    public static string FormatBytes(long bytes, bool withUnit = true)
    {
        double value = bytes;
        string unit = "B";
        if (Math.Abs(value) >= TiB) { value /= TiB; unit = "TB"; }
        else if (Math.Abs(value) >= GiB) { value /= GiB; unit = "GB"; }
        else if (Math.Abs(value) >= MiB) { value /= MiB; unit = "MB"; }
        else if (Math.Abs(value) >= KiB) { value /= KiB; unit = "KB"; }

        string number;
        if (unit == "B") number = value.ToString("0", DisplayCulture);
        else if (Math.Abs(value) >= 100) number = value.ToString("0.0", DisplayCulture);
        else number = value.ToString("0.00", DisplayCulture);
        return withUnit ? $"{number} {unit}" : number;
    }

    public static string FormatSectors(long sectors, int sectorSize) => FormatBytes(sectors * sectorSize);

    /// <summary>
    /// Converte um texto como "120GB", "1,5 GB", "512 MiB" ou "1024" em bytes.
    /// Quando não há unidade, o valor é multiplicado por <paramref name="defaultUnitBytes"/>.
    /// </summary>
    public static long ParseSize(string? text, long defaultUnitBytes = 1)
    {
        if (string.IsNullOrWhiteSpace(text))
            throw new PartitionException("Informe um tamanho (ex.: 100GB, 512MB).");

        var match = SizePattern.Match(text.Trim());
        if (!match.Success)
            throw new PartitionException($"Tamanho inválido: \"{text}\". Use algo como 100GB ou 512MB.");

        string numberText = match.Groups[1].Value;
        if (!double.TryParse(numberText.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out double number)
            || double.IsNaN(number) || double.IsInfinity(number) || number <= 0)
        {
            throw new PartitionException($"Tamanho inválido: \"{text}\".");
        }

        string unit = match.Groups[2].Value.Trim().ToLowerInvariant();
        long multiplier = unit switch
        {
            "" => defaultUnitBytes,
            "b" or "byte" or "bytes" => 1L,
            "k" or "kb" or "kib" => KiB,
            "m" or "mb" or "mib" => MiB,
            "g" or "gb" or "gib" => GiB,
            "t" or "tb" or "tib" => TiB,
            _ => throw new PartitionException($"Unidade desconhecida: \"{unit}\". Use KB, MB, GB ou TB."),
        };

        double bytes = number * multiplier;
        if (bytes < 1 || bytes > long.MaxValue / 2)
            throw new PartitionException($"Tamanho fora do intervalo permitido: \"{text}\".");
        return (long)Math.Round(bytes, MidpointRounding.AwayFromZero);
    }

    /// <summary>Converte um texto em bytes; sem unidade, interpreta como GB (uso em campos de diálogo).</summary>
    public static long ParseSizeOrGigabytes(string? text) => ParseSize(text, GiB);
}
