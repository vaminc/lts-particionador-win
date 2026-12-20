using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using LtsParticionadorWin.Core;
using LtsParticionadorWin.Native;

namespace LtsParticionadorWin.Cli;

internal static class Program
{
    private static bool _verbose;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter() },
    };

    private static int Main(string[] args)
    {
        try
        {
            Console.OutputEncoding = new UTF8Encoding(false);
        }
        catch
        {
            // console sem suporte a UTF-8
        }

        if (args.Length == 0 || IsHelp(args[0]))
        {
            PrintHelp();
            return args.Length == 0 ? 2 : 0;
        }

        try
        {
            string command = args[0].ToLowerInvariant();
            var rest = args.Skip(1).ToArray();

            // Opções globais
            string? backupDir = TakeOption(ref rest, "--backup-dir");
            bool verbose = TakeFlag(ref rest, "--verbose") | TakeFlag(ref rest, "-v");

            _verbose = verbose;
            var service = new DiskService(backupDir, verbose ? line => Console.WriteLine("  " + line) : null);
            return command switch
            {
                "list" or "ls" or "discos" => CmdList(service, rest),
                "info" or "show" => CmdInfo(service, rest),
                "create" or "new" or "criar" => CmdCreate(service, rest),
                "delete" or "del" or "rm" or "excluir" => CmdDelete(service, rest),
                "format" or "formatar" => CmdFormat(service, rest),
                "shrink" or "encolher" => CmdShrink(service, rest),
                "extend" or "estender" => CmdExtend(service, rest),
                "letter" or "letra" => CmdLetter(service, rest),
                "label" or "rotulo" or "rótulo" => CmdLabel(service, rest),
                "init" or "inicializar" => CmdInit(service, rest),
                "backup" => CmdBackup(service, rest),
                "restore" or "restaurar" => CmdRestore(service, rest),
                _ => Unknown(command),
            };
        }
        catch (UsageException ex)
        {
            Console.Error.WriteLine("Uso inválido: " + ex.Message);
            Console.Error.WriteLine("Execute 'mp --help' para ver os comandos.");
            return 2;
        }
        catch (PartitionException ex)
        {
            Console.Error.WriteLine("ERRO: " + ex.Message);
            return 1;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("ERRO inesperado: " + ex.Message);
            return 1;
        }
    }

    private static int Unknown(string command)
    {
        Console.Error.WriteLine($"Comando desconhecido: {command}");
        Console.Error.WriteLine("Execute 'mp --help' para ver os comandos.");
        return 2;
    }

    private static bool IsHelp(string arg) => arg is "-h" or "--help" or "/?" or "help" or "ajuda" or "-?";

    private static void PrintHelp()
    {
        Console.WriteLine("""
            Lts Particionador win - CLI (mp)

            Uso: mp <comando> [argumentos] [opções globais]

            Comandos:
              list | ls [--json]                     Lista os discos físicos.
              info <disco> [--json]                  Mostra partições, volumes e espaços livres do disco.
              create <disco> [opções] -y             Cria uma partição (e opcionalmente formata/monta).
                  --size <tam>      Tamanho (ex.: 100GB, 512MB). Sem --size usa todo o espaço livre útil.
                  --region <lba>    Setor inicial da região livre desejada (veja em 'info').
                  --fs <fs>         ntfs (padrão) | exfat | fat32 | raw
                  --label <texto>   Rótulo do volume.
                  --letter <x>      auto (padrão) | none | letra (D..Z)
                  --full            Formatação completa (padrão é rápida).
              delete <disco> <partição> -y           Exclui a partição (bloqueia/desmonta o volume antes).
              format <disco> <partição> [opções] -y  Formata o volume.
                  --fs <fs>         ntfs (padrão) | exfat | fat32
                  --label <texto>   Rótulo do volume.
                  --full            Formatação completa (padrão é rápida).
              shrink <disco> <partição> (--by <tam> | --to <tam>) -y
                                                     Encolhe um volume NTFS e a partição.
              extend <disco> <partição> [--by <tam>] -y
                                                     Estende a partição usando o espaço livre adjacente
                                                     (sem --by usa o máximo possível).
              letter <disco> <partição> <letra|none> Atribui (D..Z) ou remove a letra de unidade.
              label <disco> <partição> <texto>       Define o rótulo do volume (use "" para limpar).
              init <disco> <mbr|gpt> -y              Inicializa um disco sem partições com tabela MBR ou GPT.
              backup <disco>                         Salva um backup da tabela de partições.
              restore <arquivo.bkp> -y               Restaura uma tabela a partir de um backup.

            Opções globais:
              --backup-dir <pasta>   Pasta de backup (padrão: %ProgramData%\LtsParticionadorWin\Backups).
              -v, --verbose          Mostra o registro detalhado da operação em tempo real.
              -y, --yes              Confirma operações destrutivas (obrigatório exceto para leitura/letra/rótulo).

            Tamanhos usam unidades binárias: 1KB = 1024 B, 1MB = 1024 KB, 1GB = 1024 MB.

            Exemplos:
              mp list
              mp info 3
              mp create 4 --size 2GB --fs ntfs --label Testes --letter auto -y
              mp extend 4 2 -y
              mp shrink 4 2 --to 1GB -y
              mp delete 4 2 -y
            """);
    }

    // ------------------------------------------------------------------ parsing

    private sealed class UsageException : Exception
    {
        public UsageException(string message) : base(message) { }
    }

    private static bool TakeFlag(ref string[] args, string name)
    {
        var list = args.ToList();
        if (!list.Remove(name)) return false;
        args = list.ToArray();
        return true;
    }

    private static string? TakeOption(ref string[] args, string name)
    {
        var list = args.ToList();
        int index = list.IndexOf(name);
        if (index < 0) return null;
        if (index + 1 >= list.Count) throw new UsageException($"A opção {name} exige um valor.");
        string value = list[index + 1];
        list.RemoveRange(index, 2);
        args = list.ToArray();
        return value;
    }

    private static int ParseInt(string text, string what)
    {
        if (!int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value) || value < 0)
            throw new UsageException($"{what} inválido: \"{text}\".");
        return value;
    }

    private static long ParseSize(string text, string what)
    {
        try { return SizeUtil.ParseSize(text); }
        catch (PartitionException ex) { throw new UsageException($"{what}: {ex.Message}"); }
    }

    private static bool RequireYes(string[] args, string command)
    {
        if (args.Contains("-y") || args.Contains("--yes")) return true;
        Console.Error.WriteLine($"A operação '{command}' é destrutiva e exige confirmação explícita: repita o comando com -y ou --yes.");
        return false;
    }

    private static int Finish(OperationResult result)
    {
        bool verbose = _verbose;
        if (!verbose)
        {
            foreach (string line in result.Log)
                if (line.Contains("ERRO", StringComparison.Ordinal) || line.Contains("Aviso:", StringComparison.Ordinal) || line.Contains("Falha", StringComparison.Ordinal))
                    Console.Error.WriteLine(line);
        }
        if (result.BackupFiles.Count > 0 && !verbose)
        {
            foreach (string backup in result.BackupFiles)
                Console.WriteLine("Backup: " + backup);
        }
        if (result.Success)
        {
            Console.WriteLine("OK: " + result.Message);
            return 0;
        }
        Console.Error.WriteLine("ERRO: " + result.Message);
        return 1;
    }

    private static string LetterText(VolumeInfo? volume)
    {
        if (volume is null) return "-";
        return volume.DriveLetters.Count > 0 ? string.Join(",", volume.DriveLetters.Select(l => l + ":")) : "-";
    }

    // ------------------------------------------------------------------ comandos

    private static int CmdList(DiskService service, string[] args)
    {
        bool json = TakeFlag(ref args, "--json");
        var disks = service.GetDisks();
        if (args.Length > 0) throw new UsageException($"Argumento inesperado: {args[0]}.");
        if (json)
        {
            Console.WriteLine(JsonSerializer.Serialize(disks, JsonOptions));
            return 0;
        }

        Console.WriteLine($"{"Disco",-6} {"Estilo",-6} {"Tamanho",-12} {"Setores",-12} {"Barramento",-10} {"Partições",-9} Modelo");
        foreach (var disk in disks)
        {
            string system = disk.IsSystemDisk ? " (sistema)" : "";
            Console.WriteLine($"{disk.Number,-6} {disk.StyleDisplay,-6} {SizeUtil.FormatBytes(disk.SizeBytes),-12} {disk.TotalSectors,-12} {disk.BusType,-10} {disk.Partitions.Count,-9} {disk.DisplayName}{system}");
        }
        if (disks.Count == 0) Console.WriteLine("Nenhum disco físico encontrado.");
        return 0;
    }

    private static int CmdInfo(DiskService service, string[] args)
    {
        bool json = TakeFlag(ref args, "--json");
        if (args.Length != 1) throw new UsageException("Uso: mp info <disco> [--json]");
        int number = ParseInt(args[0], "Número do disco");
        var disk = service.GetDisk(number) ?? throw new PartitionException($"Disco {number} não encontrado.");
        if (json)
        {
            Console.WriteLine(JsonSerializer.Serialize(disk, JsonOptions));
            return 0;
        }

        Console.WriteLine($"Disco {disk.Number}: {disk.DisplayName}");
        Console.WriteLine($"  Caminho:      {disk.Path}");
        Console.WriteLine($"  Tamanho:      {SizeUtil.FormatBytes(disk.SizeBytes)} ({disk.SizeBytes} bytes, {disk.TotalSectors} setores de {disk.SectorSize} bytes)");
        Console.WriteLine($"  Barramento:   {(string.IsNullOrEmpty(disk.BusType) ? "desconhecido" : disk.BusType)}" + (string.IsNullOrEmpty(disk.Serial) ? "" : $"   Serial: {disk.Serial}"));
        Console.WriteLine($"  Tabela:       {disk.StyleDisplay}" + (disk.Style == PartitionStyle.Mbr ? $"   Assinatura: {disk.DiskSignature:X8}" : disk.Style == PartitionStyle.Gpt ? $"   GUID: {disk.GptDiskGuid}" : ""));
        if (disk.Style != PartitionStyle.Raw)
            Console.WriteLine($"  Utilizável:   setores {disk.UsableStartLba}..{disk.UsableEndLba - 1} ({SizeUtil.FormatBytes((disk.UsableEndLba - disk.UsableStartLba) * disk.SectorSize)})");
        if (disk.IsSystemDisk) Console.WriteLine("  *** Disco do sistema ***");

        Console.WriteLine();
        Console.WriteLine("Partições:");
        if (disk.Partitions.Count == 0)
        {
            Console.WriteLine("  (nenhuma)");
        }
        else
        {
            Console.WriteLine($"{"Nº",-4} {"Início",-14} {"Tamanho",-12} {"Início(LBA)",-12} {"Setores",-12} {"Letra",-6} {"FS",-8} {"Rótulo",-18} {"Tipo",-20} Situação");
            foreach (var part in disk.Partitions)
            {
                var vol = part.Volume;
                string label = part.DisplayLabel;
                if (label.Length > 17) label = label[..16] + "…";
                string status = part.IsProtected ? "protegida" : (vol is null ? "sem volume" : (vol.HasFileSystem ? "ok" : "sem formatação"));
                if (vol is not null && vol.TotalBytes > 0 && vol.FreeBytes > 0)
                    status += $" ({SizeUtil.FormatBytes(vol.FreeBytes)} livres)";
                Console.WriteLine($"{part.Number,-4} {SizeUtil.FormatBytes(part.StartOffset),-14} {SizeUtil.FormatBytes(part.Length),-12} {part.StartLba,-12} {part.LengthSectors,-12} {LetterText(vol),-6} {(vol is null ? "-" : vol.DisplayName),-8} {label,-18} {part.TypeDisplay,-20} {status}");
            }
        }

        Console.WriteLine();
        Console.WriteLine("Espaços livres:");
        var regions = LayoutPlanner.GetAllocatableRegions(disk.FreeRegions, disk.SectorSize);
        if (regions.Count == 0)
        {
            Console.WriteLine("  (nenhum espaço livre alinhado disponível)");
        }
        else
        {
            foreach (var region in regions)
            {
                Console.WriteLine($"  setor inicial {region.StartLba} (offset {region.StartLba * disk.SectorSize} bytes) — até {SizeUtil.FormatBytes(region.MaxSectors * disk.SectorSize)} ({region.MaxSectors} setores) — use --region {region.StartLba}");
            }
        }
        return 0;
    }

    private static int CmdCreate(DiskService service, string[] args)
    {
        bool yes = TakeFlag(ref args, "-y") | TakeFlag(ref args, "--yes");
        bool full = TakeFlag(ref args, "--full");
        bool noFormat = TakeFlag(ref args, "--no-format");
        string? sizeText = TakeOption(ref args, "--size");
        string? regionText = TakeOption(ref args, "--region");
        string? fsText = TakeOption(ref args, "--fs");
        string? label = TakeOption(ref args, "--label");
        string? letterText = TakeOption(ref args, "--letter");
        if (!yes && !RequireYes(args, "create")) return 2;
        if (args.Length != 1) throw new UsageException("Uso: mp create <disco> [--size <tam>] [--fs <fs>] [--label <texto>] [--letter auto|none|X] [-y]");
        int diskNumber = ParseInt(args[0], "Número do disco");

        var options = new CreatePartitionOptions
        {
            SizeBytes = sizeText is null ? null : ParseSize(sizeText, "Tamanho"),
            FreeRegionStartLba = regionText is null ? null : long.Parse(regionText, CultureInfo.InvariantCulture),
            FileSystem = FileSystemKind.Ntfs,
            Label = label ?? "",
            QuickFormat = !full,
        };
        if (noFormat || (fsText is not null && fsText.Equals("raw", StringComparison.OrdinalIgnoreCase)))
        {
            options = new CreatePartitionOptions
            {
                SizeBytes = options.SizeBytes,
                FreeRegionStartLba = options.FreeRegionStartLba,
                FileSystem = FileSystemKind.Raw,
                Label = "",
                QuickFormat = options.QuickFormat,
            };
        }
        else if (fsText is not null)
        {
            if (!FileSystemKinds.TryParse(fsText, out var fs) || fs is not (FileSystemKind.Ntfs or FileSystemKind.ExFat or FileSystemKind.Fat32))
                throw new UsageException($"Sistema de arquivos inválido: \"{fsText}\". Use ntfs, exfat, fat32 ou raw.");
            options = new CreatePartitionOptions
            {
                SizeBytes = options.SizeBytes,
                FreeRegionStartLba = options.FreeRegionStartLba,
                FileSystem = fs,
                Label = options.Label,
                QuickFormat = options.QuickFormat,
            };
        }

        if (letterText is null || letterText.Equals("auto", StringComparison.OrdinalIgnoreCase) || letterText.Equals("automática", StringComparison.OrdinalIgnoreCase))
        {
            options = new CreatePartitionOptions
            {
                SizeBytes = options.SizeBytes, FreeRegionStartLba = options.FreeRegionStartLba, FileSystem = options.FileSystem,
                Label = options.Label, QuickFormat = options.QuickFormat, LetterMode = LetterMode.Auto,
            };
        }
        else if (letterText.Equals("none", StringComparison.OrdinalIgnoreCase) || letterText.Equals("nenhuma", StringComparison.OrdinalIgnoreCase))
        {
            options = new CreatePartitionOptions
            {
                SizeBytes = options.SizeBytes, FreeRegionStartLba = options.FreeRegionStartLba, FileSystem = options.FileSystem,
                Label = options.Label, QuickFormat = options.QuickFormat, LetterMode = LetterMode.None,
            };
        }
        else
        {
            string trimmed = letterText.Trim().TrimEnd(':');
            if (trimmed.Length != 1 || !char.IsLetter(trimmed[0]))
                throw new UsageException($"Letra inválida: \"{letterText}\". Use auto, none ou uma letra de D a Z.");
            options = new CreatePartitionOptions
            {
                SizeBytes = options.SizeBytes, FreeRegionStartLba = options.FreeRegionStartLba, FileSystem = options.FileSystem,
                Label = options.Label, QuickFormat = options.QuickFormat, LetterMode = LetterMode.Specific, Letter = char.ToUpperInvariant(trimmed[0]),
            };
        }

        var result = service.CreatePartition(diskNumber, options);
        return Finish(result);
    }

    private static int CmdDelete(DiskService service, string[] args)
    {
        bool yes = TakeFlag(ref args, "-y") | TakeFlag(ref args, "--yes");
        if (!yes && !RequireYes(args, "delete")) return 2;
        if (args.Length != 2) throw new UsageException("Uso: mp delete <disco> <partição> -y");
        int disk = ParseInt(args[0], "Número do disco");
        int part = ParseInt(args[1], "Número da partição");
        return Finish(service.DeletePartition(disk, part));
    }

    private static int CmdFormat(DiskService service, string[] args)
    {
        bool yes = TakeFlag(ref args, "-y") | TakeFlag(ref args, "--yes");
        bool full = TakeFlag(ref args, "--full");
        string? fsText = TakeOption(ref args, "--fs");
        string? label = TakeOption(ref args, "--label");
        if (!yes && !RequireYes(args, "format")) return 2;
        if (args.Length != 2) throw new UsageException("Uso: mp format <disco> <partição> [--fs ntfs|exfat|fat32] [--label <texto>] [-y]");
        int disk = ParseInt(args[0], "Número do disco");
        int part = ParseInt(args[1], "Número da partição");
        var fs = FileSystemKind.Ntfs;
        if (fsText is not null && (!FileSystemKinds.TryParse(fsText, out fs) || fs is not (FileSystemKind.Ntfs or FileSystemKind.ExFat or FileSystemKind.Fat32)))
            throw new UsageException($"Sistema de arquivos inválido: \"{fsText}\". Use ntfs, exfat ou fat32.");
        var result = service.FormatPartition(disk, part, new FormatOptions { FileSystem = fs, Label = label ?? "", Quick = !full });
        return Finish(result);
    }

    private static int CmdShrink(DiskService service, string[] args)
    {
        bool yes = TakeFlag(ref args, "-y") | TakeFlag(ref args, "--yes");
        string? by = TakeOption(ref args, "--by");
        string? to = TakeOption(ref args, "--to");
        if (!yes && !RequireYes(args, "shrink")) return 2;
        if (args.Length != 2) throw new UsageException("Uso: mp shrink <disco> <partição> (--by <tam> | --to <tam>) -y");
        if ((by is null) == (to is null)) throw new UsageException("Informe exatamente uma opção: --by <tam> (quanto encolher) ou --to <tam> (novo tamanho).");
        int disk = ParseInt(args[0], "Número do disco");
        int part = ParseInt(args[1], "Número da partição");
        var options = new ShrinkOptions
        {
            ByBytes = by is null ? null : ParseSize(by, "Tamanho a encolher"),
            ToBytes = to is null ? null : ParseSize(to, "Novo tamanho"),
        };
        return Finish(service.ShrinkPartition(disk, part, options));
    }

    private static int CmdExtend(DiskService service, string[] args)
    {
        bool yes = TakeFlag(ref args, "-y") | TakeFlag(ref args, "--yes");
        string? by = TakeOption(ref args, "--by");
        if (!yes && !RequireYes(args, "extend")) return 2;
        if (args.Length != 2) throw new UsageException("Uso: mp extend <disco> <partição> [--by <tam>] -y");
        int disk = ParseInt(args[0], "Número do disco");
        int part = ParseInt(args[1], "Número da partição");
        var options = new ExtendOptions { ByBytes = by is null ? null : ParseSize(by, "Tamanho a estender") };
        return Finish(service.ExtendPartition(disk, part, options));
    }

    private static int CmdLetter(DiskService service, string[] args)
    {
        if (args.Length != 3) throw new UsageException("Uso: mp letter <disco> <partição> <letra|none>");
        int disk = ParseInt(args[0], "Número do disco");
        int part = ParseInt(args[1], "Número da partição");
        string value = args[2].Trim().TrimEnd(':');
        OperationResult result;
        if (value.Equals("none", StringComparison.OrdinalIgnoreCase) || value.Equals("nenhuma", StringComparison.OrdinalIgnoreCase) || value == "-")
            result = service.RemoveDriveLetter(disk, part);
        else if (value.Length == 1 && char.IsLetter(value[0]))
            result = service.SetDriveLetter(disk, part, char.ToUpperInvariant(value[0]));
        else
            throw new UsageException($"Letra inválida: \"{args[2]}\". Use uma letra de D a Z ou none.");
        return Finish(result);
    }

    private static int CmdLabel(DiskService service, string[] args)
    {
        if (args.Length != 3) throw new UsageException("Uso: mp label <disco> <partição> <texto>");
        int disk = ParseInt(args[0], "Número do disco");
        int part = ParseInt(args[1], "Número da partição");
        return Finish(service.SetLabel(disk, part, args[2]));
    }

    private static int CmdInit(DiskService service, string[] args)
    {
        bool yes = TakeFlag(ref args, "-y") | TakeFlag(ref args, "--yes");
        if (!yes && !RequireYes(args, "init")) return 2;
        if (args.Length != 2) throw new UsageException("Uso: mp init <disco> <mbr|gpt> -y");
        int disk = ParseInt(args[0], "Número do disco");
        PartitionStyle style = args[1].ToLowerInvariant() switch
        {
            "mbr" => PartitionStyle.Mbr,
            "gpt" => PartitionStyle.Gpt,
            _ => throw new UsageException($"Estilo inválido: \"{args[1]}\". Use mbr ou gpt."),
        };
        return Finish(service.InitializeDisk(disk, style));
    }

    private static int CmdBackup(DiskService service, string[] args)
    {
        if (args.Length != 1) throw new UsageException("Uso: mp backup <disco>");
        int disk = ParseInt(args[0], "Número do disco");
        return Finish(service.BackupDiskTable(disk));
    }

    private static int CmdRestore(DiskService service, string[] args)
    {
        bool yes = TakeFlag(ref args, "-y") | TakeFlag(ref args, "--yes");
        if (!yes && !RequireYes(args, "restore")) return 2;
        if (args.Length != 1) throw new UsageException("Uso: mp restore <arquivo.bkp> -y");
        return Finish(service.RestoreBackup(args[0]));
    }
}
