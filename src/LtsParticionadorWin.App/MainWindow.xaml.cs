using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using LtsParticionadorWin.App.Controls;
using LtsParticionadorWin.Core;
using LtsParticionadorWin.Native;

namespace LtsParticionadorWin.App;

public sealed class DiskListItem
{
    public DiskListItem(DiskInfo disk) => Disk = disk;
    public DiskInfo Disk { get; }

    public string NumberText => $"Disco {Disk.Number}";
    public string Model => Disk.DisplayName;
    public string SizeText => SizeUtil.FormatBytes(Disk.SizeBytes);
    public string PartsText => Disk.Style == PartitionStyle.Raw
        ? "sem tabela"
        : Disk.Partitions.Count == 1 ? "1 partição" : $"{Disk.Partitions.Count} partições";
    public string StyleText => Disk.StyleDisplay;
    public Brush StyleBadgeBrush => Disk.Style switch
    {
        PartitionStyle.Mbr => MainWindow.ThemeBrush("BadgeMbrBg"),
        PartitionStyle.Gpt => MainWindow.ThemeBrush("BadgeGptBg"),
        _ => MainWindow.ThemeBrush("BadgeRawBg"),
    };
    public Brush StyleTextBrush => Disk.Style switch
    {
        PartitionStyle.Mbr => MainWindow.ThemeBrush("BadgeMbrFg"),
        PartitionStyle.Gpt => MainWindow.ThemeBrush("BadgeGptFg"),
        _ => MainWindow.ThemeBrush("BadgeRawFg"),
    };
    public Visibility SystemVisibility => Disk.IsSystemDisk ? Visibility.Visible : Visibility.Collapsed;
}

public sealed class PartitionRow
{
    public PartitionInfo? Partition { get; init; }
    public FreeRegion? FreeRegion { get; init; }
    public Brush AccentBrush { get; init; } = Brushes.Gray;
    public Brush BorderBrush { get; init; } = Brushes.Gray;
    public string NumberText { get; init; } = "";
    public string TypeText { get; init; } = "";
    public string SizeText { get; init; } = "";
    public string StartText { get; init; } = "";
    public string LetterText { get; init; } = "";
    public string FsText { get; init; } = "";
    public string LabelText { get; init; } = "";
    public string StatusText { get; init; } = "";
    public bool IsFree => Partition is null;
}

public partial class MainWindow : Window
{
    private readonly DiskService _service;
    private readonly string? _screenshotPath;
    private readonly int? _initialDisk;
    private readonly int? _initialPartition;
    private readonly bool _demoData;

    private List<DiskInfo> _disks = new();
    private List<PartitionRow> _rows = new();
    private List<MapSegment> _segments = new();
    private DiskInfo? _currentDisk;
    private PartitionInfo? _selectedPartition;
    private long? _selectedFreeStart;
    private bool _syncing;
    private bool _busy;
    private bool _loaded;

    private string _statusBrushKey = "TextSecondary";

    internal static Brush ThemeBrush(string key) =>
        Application.Current?.TryFindResource(key) as Brush ?? Brushes.Gray;

    public MainWindow(string? screenshotPath, int width, int height, int? selectDisk, int? selectPartition, bool demoData = false)
    {
        InitializeComponent();
        _screenshotPath = screenshotPath;
        _width = width;
        _height = height;
        _initialDisk = selectDisk;
        _initialPartition = selectPartition;
        _demoData = demoData;
        Width = width;
        Height = height;

        _service = new DiskService(null, OnServiceLog);
        Loaded += MainWindow_Loaded;
        SourceInitialized += (_, _) => ThemeManager.ApplyWindowChrome(this);
        ThemeButton.Content = ThemeManager.IsDark ? "Tema claro" : "Tema escuro";
        ThemeManager.ThemeChanged += OnThemeChanged;
        Closed += (_, _) => ThemeManager.ThemeChanged -= OnThemeChanged;
        if (_demoData)
        {
            AdminText.Text = "Demonstração (dados fictícios)";
        }
        else
        {
            try
            {
                AdminText.Text = DiskService.IsElevated() ? "Executando como administrador" : "Sem privilégios de administrador";
            }
            catch
            {
                AdminText.Text = "";
            }
        }
    }

    private void OnThemeChanged()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(OnThemeChanged));
            return;
        }
        ThemeButton.Content = ThemeManager.IsDark ? "Tema claro" : "Tema escuro";
        ThemeManager.ApplyWindowChrome(this);
        StatusText.Foreground = ThemeBrush(_statusBrushKey);
        if (_disks.Count > 0 && !_busy)
        {
            BindDisks(
                _currentDisk?.Number,
                _selectedPartition?.Number,
                _selectedFreeStart,
                _selectedPartition?.StartLba);
        }
        else
        {
            DiskMap.InvalidateVisual();
        }
    }

    private void ThemeButton_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        ThemeManager.Toggle();
    }

    private readonly int _width;
    private readonly int _height;

    // ------------------------------------------------------------------ carga inicial e screenshot

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        if (_loaded) return;
        _loaded = true;

        int? disk = _initialDisk;
        if (disk is null && _disks.Count > 0) disk = _disks[0].Number;
        await ReloadAsync(disk, _initialPartition, null, null);

        if (_screenshotPath is not null)
        {
            try
            {
                await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                await Task.Delay(250);
                await CaptureScreenshotAsync(_screenshotPath);
            }
            catch (Exception ex)
            {
                try
                {
                    File.WriteAllText(Path.Combine(Path.GetTempPath(), "meu-particionador-screenshot-error.txt"), ex.ToString());
                }
                catch
                {
                    // nada mais a fazer
                }
            }
            Close();
        }
    }

    private async Task CaptureScreenshotAsync(string path)
    {
        RootGrid.UpdateLayout();
        var dpi = VisualTreeHelper.GetDpi(RootGrid);
        double width = RootGrid.ActualWidth;
        double height = RootGrid.ActualHeight;
        if (width <= 0 || height <= 0) throw new InvalidOperationException("Janela sem dimensões para captura.");
        int pixelWidth = Math.Max(1, (int)Math.Round(width * dpi.DpiScaleX));
        int pixelHeight = Math.Max(1, (int)Math.Round(height * dpi.DpiScaleY));
        var bitmap = new RenderTargetBitmap(pixelWidth, pixelHeight, 96 * dpi.DpiScaleX, 96 * dpi.DpiScaleY, PixelFormats.Pbgra32);
        bitmap.Render(RootGrid);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        string full = Path.GetFullPath(path);
        string? dir = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        using var stream = File.Create(full);
        encoder.Save(stream);
    }

    private async Task ReloadAsync(int? preferDisk, int? preferPart = null, long? preferFreeStart = null, long? preferPartStartLba = null)
    {
        SetBusy(true, "Carregando discos e volumes...");
        try
        {
            IReadOnlyList<DiskInfo> disks = _demoData
                ? DemoData.CreateDisks()
                : await Task.Run(() => _service.GetDisks());
            _disks = disks.ToList();
            BindDisks(preferDisk, preferPart, preferFreeStart, preferPartStartLba);
            if (_disks.Count == 0)
                SetStatus("Nenhum disco físico encontrado.", "TextSecondary");
            else
                SetStatus("Pronto.", "TextSecondary");
        }
        catch (Exception ex)
        {
            _disks = new List<DiskInfo>();
            DiskList.ItemsSource = null;
            DiskCountText.Text = "";
            ClearView();
            SetStatus("Falha ao carregar discos: " + ex.Message, "Danger");
            if (_screenshotPath is null)
                MessageBox.Show(this, ex.Message, "Lts Particionador win", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void BindDisks(int? preferDisk, int? preferPart, long? preferFreeStart, long? preferPartStartLba)
    {
        _syncing = true;
        var items = _disks.Select(d => new DiskListItem(d)).ToList();
        DiskList.ItemsSource = items;
        DiskCountText.Text = items.Count == 1 ? "1 disco físico detectado" : $"{items.Count} discos físicos detectados";
        var chosen = items.FirstOrDefault(i => i.Disk.Number == preferDisk) ?? items.FirstOrDefault();
        DiskList.SelectedItem = chosen;
        _syncing = false;

        if (chosen is null)
        {
            ClearView();
            return;
        }
        LoadDisk(chosen.Disk, preferPart, preferFreeStart, preferPartStartLba);
    }

    private void ClearView()
    {
        _currentDisk = null;
        _selectedPartition = null;
        _selectedFreeStart = null;
        _rows.Clear();
        _segments = new List<MapSegment>();
        DiskMap.Segments = null;
        DiskMap.SelectedSegment = null;
        PartitionGrid.ItemsSource = null;
        EmptyText.Visibility = Visibility.Collapsed;
        DiskTitleText.Text = "Nenhum disco encontrado";
        DiskSubtitleText.Text = "";
        DiskFreeText.Text = "";
        DiskStyleText.Text = "";
        MapHintText.Text = "";
        UpdateButtons();
    }

    private void LoadDisk(DiskInfo disk, int? preferPart, long? preferFreeStart, long? preferPartStartLba)
    {
        _currentDisk = disk;
        _selectedPartition = null;
        _selectedFreeStart = null;
        UpdateDiskHeader(disk);
        BuildMapAndRows(disk);
        RestoreSelection(disk, preferPart, preferFreeStart, preferPartStartLba);
    }

    private void RestoreSelection(DiskInfo disk, int? preferPart, long? preferFreeStart, long? preferPartStartLba)
    {
        PartitionRow? row = null;
        if (preferPartStartLba is long startLba)
            row = _rows.FirstOrDefault(r => r.Partition?.StartLba == startLba);
        if (row is null && preferPart is int number)
            row = _rows.FirstOrDefault(r => r.Partition?.Number == number);
        if (row is null && preferFreeStart is long freeStart)
            row = _rows.FirstOrDefault(r => r.FreeRegion?.StartLba == freeStart);
        if (row is null && preferPart is null && preferFreeStart is null && preferPartStartLba is null
            && disk.Partitions.Count > 0 && _selectedPartition is null && _selectedFreeStart is null)
        {
            // Sem preferência explícita: mantém nada selecionado para evitar ações acidentais.
        }
        SelectRow(row, syncGrid: true);
    }

    // ------------------------------------------------------------------ construção da visão do disco

    private static (Brush Fill, Brush Accent) PaletteFor(PartitionInfo part, PartitionStyle style)
    {
        if (style == PartitionStyle.Gpt)
        {
            if (part.GptTypeGuid == GptGuids.EfiSystem) return (ThemeBrush("MapEfiFill"), ThemeBrush("MapEfiAccent"));
            if (part.GptTypeGuid == GptGuids.Msr) return (ThemeBrush("MapReservedFill"), ThemeBrush("MapReservedAccent"));
            if (part.GptTypeGuid == GptGuids.Recovery) return (ThemeBrush("MapRecoveryFill"), ThemeBrush("MapRecoveryAccent"));
            if (part.GptTypeGuid == GptGuids.BasicData) return (ThemeBrush("MapBasicFill"), ThemeBrush("MapBasicAccent"));
            return (ThemeBrush("MapOtherFill"), ThemeBrush("MapOtherAccent"));
        }
        return part.MbrType switch
        {
            0x07 or 0x0B or 0x0C or 0x06 or 0x0E => (ThemeBrush("MapBasicFill"), ThemeBrush("MapBasicAccent")),
            0xEF => (ThemeBrush("MapEfiFill"), ThemeBrush("MapEfiAccent")),
            0x27 => (ThemeBrush("MapRecoveryFill"), ThemeBrush("MapRecoveryAccent")),
            _ => (ThemeBrush("MapOtherFill"), ThemeBrush("MapOtherAccent")),
        };
    }

    private static string LettersText(VolumeInfo? volume)
    {
        if (volume is null || volume.DriveLetters.Count == 0) return "—";
        return string.Join(", ", volume.DriveLetters.Select(l => l + ":"));
    }

    private static string PartitionStatus(PartitionInfo part)
    {
        if (part.IsProtected)
        {
            if (part.Volume?.IsSystem == true) return "Sistema (protegida)";
            if (part.IsActive) return "Ativa (protegida)";
            return "Protegida";
        }
        var vol = part.Volume;
        if (vol is null) return "Sem volume";
        if (!vol.HasFileSystem) return "Não formatado";
        if (vol.IsSystem) return "Sistema";
        if (vol.TotalBytes > 0 && vol.FreeBytes >= 0)
        {
            double freePercent = 100.0 * vol.FreeBytes / vol.TotalBytes;
            return $"{freePercent:0}% livre";
        }
        return "OK";
    }

    private PartitionRow BuildPartitionRow(PartitionInfo part, int sectorSize, Brush accent, Brush border)
    {
        var vol = part.Volume;
        string fs = vol is null ? "—" : vol.HasFileSystem ? vol.FileSystemName : "RAW";
        string label = part.DisplayLabel.Length > 0 ? part.DisplayLabel : "—";
        return new PartitionRow
        {
            Partition = part,
            AccentBrush = accent,
            BorderBrush = border,
            NumberText = part.Number.ToString(),
            TypeText = part.TypeDisplay,
            SizeText = SizeUtil.FormatBytes(part.Length),
            StartText = SizeUtil.FormatBytes(part.StartOffset),
            LetterText = LettersText(vol),
            FsText = fs,
            LabelText = label,
            StatusText = PartitionStatus(part),
        };
    }

    private static string BuildPartitionTooltip(PartitionInfo part, DiskInfo disk)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Partição {part.Number} — {part.TypeDisplay}");
        sb.AppendLine($"Tamanho: {SizeUtil.FormatBytes(part.Length)} ({part.LengthSectors} setores)");
        sb.AppendLine($"Início: {SizeUtil.FormatBytes(part.StartOffset)} (setor {part.StartLba})");
        if (part.Volume is { } vol)
        {
            sb.AppendLine($"Letra: {LettersText(vol)}");
            sb.AppendLine($"Sistema de arquivos: {(vol.HasFileSystem ? vol.FileSystemName : "não formatado")}");
            sb.AppendLine($"Rótulo: {vol.DisplayLabel}");
            if (vol.TotalBytes > 0 && vol.FreeBytes >= 0)
                sb.AppendLine($"Uso: {SizeUtil.FormatBytes(Math.Max(0, vol.TotalBytes - vol.FreeBytes))} de {SizeUtil.FormatBytes(vol.TotalBytes)}");
        }
        else
        {
            sb.AppendLine("Sem volume reconhecido pelo Windows");
        }
        if (part.IsProtected) sb.AppendLine("Partição protegida: não pode ser excluída.");
        return sb.ToString().TrimEnd();
    }

    private void BuildMapAndRows(DiskInfo disk)
    {
        _rows = new List<PartitionRow>();
        var segments = new List<MapSegment>();

        if (disk.Style == PartitionStyle.Raw)
        {
            segments.Add(new MapSegment
            {
                Title = "Disco não inicializado",
                Detail = $"{SizeUtil.FormatBytes(disk.SizeBytes)} • use Inicializar disco",
                Tooltip = $"Disco {disk.Number} sem tabela de partições reconhecida.\nTamanho: {SizeUtil.FormatBytes(disk.SizeBytes)}\nUse \"Inicializar disco\" para gravar uma tabela MBR ou GPT.",
                Sectors = Math.Max(1, disk.TotalSectors),
                Fill = ThemeBrush("MapOtherFill"),
                Accent = ThemeBrush("MapOtherAccent"),
                Border = ThemeBrush("MapOtherAccent"),
                DashedBorder = true,
            });
            EmptyText.Visibility = Visibility.Visible;
        }
        else
        {
            var entries = new List<(long Start, PartitionInfo? Part, FreeRegion? Free)>();
            foreach (var part in disk.Partitions) entries.Add((part.StartLba, part, null));
            foreach (var free in disk.FreeRegions)
            {
                // Lacunas pequenas demais para uma partição alinhada em 1 MB não aparecem.
                if (LayoutPlanner.GetAllocatableRegion(free, disk.SectorSize) is null) continue;
                entries.Add((free.StartLba, null, free));
            }

            foreach (var entry in entries.OrderBy(x => x.Start))
            {
                if (entry.Part is PartitionInfo part)
                {
                    var (fill, accent) = PaletteFor(part, disk.Style);
                    var row = BuildPartitionRow(part, disk.SectorSize, accent, accent);
                    _rows.Add(row);
                    var vol = part.Volume;
                    string title = vol?.DriveLetter is string dl
                        ? $"{dl}:" + (part.DisplayLabel.Length > 0 ? " " + part.DisplayLabel : "")
                        : (part.DisplayLabel.Length > 0 ? part.DisplayLabel : part.TypeDisplay);
                    string fs = vol is null ? "" : vol.HasFileSystem ? vol.FileSystemName : "RAW";
                    string detail = SizeUtil.FormatBytes(part.Length) + (fs.Length > 0 ? $" · {fs}" : "");
                    double used = 0;
                    if (vol != null && vol.HasFileSystem && vol.TotalBytes > 0 && vol.FreeBytes >= 0)
                        used = Math.Clamp((double)(vol.TotalBytes - vol.FreeBytes) / vol.TotalBytes, 0, 1);
                    segments.Add(new MapSegment
                    {
                        Title = title,
                        Detail = detail,
                        Tooltip = BuildPartitionTooltip(part, disk),
                        Sectors = Math.Max(1, part.LengthSectors),
                        Tag = row,
                        Partition = part,
                        UsedFraction = used,
                        Fill = fill,
                        Accent = accent,
                        Border = accent,
                    });
                }
                else if (entry.Free is FreeRegion free)
                {
                    long freeBytes = free.LengthSectors * disk.SectorSize;
                    var row = new PartitionRow
                    {
                        FreeRegion = free,
                        AccentBrush = ThemeBrush("MapFreeAccent"),
                        BorderBrush = ThemeBrush("MapFreeAccent"),
                        NumberText = "—",
                        TypeText = "Não alocado",
                        SizeText = SizeUtil.FormatBytes(freeBytes),
                        StartText = SizeUtil.FormatBytes(free.StartLba * disk.SectorSize),
                        LetterText = "—",
                        FsText = "—",
                        LabelText = "—",
                        StatusText = "Disponível",
                    };
                    _rows.Add(row);
                    segments.Add(new MapSegment
                    {
                        Title = "Não alocado",
                        Detail = SizeUtil.FormatBytes(freeBytes),
                        Tooltip = $"Espaço não alocado\nTamanho: {SizeUtil.FormatBytes(freeBytes)}\nInício: {SizeUtil.FormatBytes(free.StartLba * disk.SectorSize)} (setor {free.StartLba})\nFim: {SizeUtil.FormatBytes(free.EndLba * disk.SectorSize)}\nSelecione e use \"Novo volume\" para criar uma partição aqui.",
                        Sectors = Math.Max(1, free.LengthSectors),
                        Tag = row,
                        Fill = ThemeBrush("MapFreeFill"),
                        Accent = ThemeBrush("MapFreeAccent"),
                        Border = ThemeBrush("MapFreeAccent"),
                        DashedBorder = true,
                    });
                }
            }

            bool nothing = disk.Partitions.Count == 0 && _rows.Count == 0;
            EmptyText.Visibility = nothing ? Visibility.Visible : Visibility.Collapsed;
            EmptyText.Text = disk.Partitions.Count == 0 && _rows.Count > 0
                ? "Este disco não possui partições. Selecione o espaço não alocado e use \"Novo volume\"."
                : "Este disco não possui uma tabela de partições reconhecida.\nUse \"Inicializar disco\" para criar uma tabela MBR ou GPT.";
        }

        _segments = segments;
        DiskMap.Segments = segments;
        DiskMap.SelectedSegment = null;
        PartitionGrid.ItemsSource = _rows;
    }

    private void UpdateDiskHeader(DiskInfo disk)
    {
        DiskTitleText.Text = $"Disco {disk.Number} — {disk.DisplayName}";
        string bus = string.IsNullOrWhiteSpace(disk.BusType) ? "" : $" • {disk.BusType}";
        string serial = string.IsNullOrWhiteSpace(disk.Serial) ? "" : $" • S/N {disk.Serial}";
        string parts = disk.Partitions.Count == 1 ? "1 partição" : $"{disk.Partitions.Count} partições";
        DiskSubtitleText.Text = $"{SizeUtil.FormatBytes(disk.SizeBytes)} • setor de {disk.SectorSize} bytes • {parts}{bus}{serial}";

        if (disk.Style == PartitionStyle.Raw)
        {
            DiskFreeText.Text = "Disco não inicializado";
            DiskFreeText.Foreground = ThemeBrush("MapOtherAccent");
            DiskStyleText.Text = "Tabela: nenhuma (RAW)";
            MapHintText.Text = "Inicialize o disco para criar partições";
        }
        else
        {
            var alloc = LayoutPlanner.GetAllocatableRegions(disk.FreeRegions, disk.SectorSize);
            long allocBytes = alloc.Sum(r => r.MaxSectors) * disk.SectorSize;
            DiskFreeText.Text = $"{SizeUtil.FormatBytes(allocBytes)} disponíveis";
            DiskFreeText.Foreground = ThemeBrush("MapFreeAccent");
            DiskStyleText.Text = disk.Style == PartitionStyle.Mbr
                ? $"Tabela MBR • assinatura {disk.DiskSignature:X8}"
                : $"Tabela GPT • disco {disk.GptDiskGuid}";
            MapHintText.Text = "Clique em um segmento para selecioná-lo";
        }
    }

    // ------------------------------------------------------------------ seleção e estado dos botões

    private void SelectRow(PartitionRow? row, bool syncGrid)
    {
        if (syncGrid)
        {
            _syncing = true;
            PartitionGrid.SelectedItem = row;
            _syncing = false;
        }
        ApplySelection(row);
        if (row is not null) PartitionGrid.ScrollIntoView(row);
    }

    private void ApplySelection(PartitionRow? row)
    {
        if (row?.Partition is { } part)
        {
            _selectedPartition = part;
            _selectedFreeStart = null;
        }
        else if (row?.FreeRegion is { } free)
        {
            _selectedPartition = null;
            _selectedFreeStart = free.StartLba;
        }
        else
        {
            _selectedPartition = null;
            _selectedFreeStart = null;
        }
        DiskMap.SelectedSegment = row is null ? null : _segments.FirstOrDefault(s => ReferenceEquals(s.Tag, row));
        UpdateButtons();
    }

    private void SetAllButtonsEnabled(bool enabled)
    {
        ThemeButton.IsEnabled = enabled;
        NewVolumeButton.IsEnabled = enabled;
        ExtendButton.IsEnabled = enabled;
        ShrinkButton.IsEnabled = enabled;
        FormatButton.IsEnabled = enabled;
        LabelButton.IsEnabled = enabled;
        LetterButton.IsEnabled = enabled;
        InitButton.IsEnabled = enabled;
        DeleteButton.IsEnabled = enabled;
        BackupButton.IsEnabled = enabled;
        RestoreButton.IsEnabled = enabled;
        RefreshButton.IsEnabled = enabled;
        DiskList.IsEnabled = enabled;
        PartitionGrid.IsEnabled = enabled;
    }

    private void UpdateButtons()
    {
        bool hasDisk = _currentDisk is not null;
        var disk = _currentDisk;
        var part = _selectedPartition;
        bool isRaw = disk?.Style == PartitionStyle.Raw;
        bool hasAlloc = false;
        if (disk is not null && !isRaw)
            hasAlloc = LayoutPlanner.GetAllocatableRegions(disk.FreeRegions, disk.SectorSize).Count > 0;

        InitButton.Visibility = isRaw ? Visibility.Visible : Visibility.Collapsed;
        if (_busy)
        {
            SetAllButtonsEnabled(false);
            return;
        }

        bool canExtend = false;
        bool canShrink = false;
        if (part is not null && disk is not null)
        {
            if (!part.IsProtected
                && LayoutPlanner.FindAdjacentFreeRegion(part, disk.FreeRegions) is not null
                && (part.Volume is null || !part.Volume.HasFileSystem || part.Volume.IsNtfs || part.Volume.IsRefs))
                canExtend = true;
            if (!part.IsProtected && part.Volume is { IsNtfs: true, IsSystem: false, NtfsNumberSectors: > 0 })
                canShrink = true;
        }

        NewVolumeButton.IsEnabled = hasDisk && !isRaw && hasAlloc;
        InitButton.IsEnabled = hasDisk && isRaw;
        ExtendButton.IsEnabled = canExtend;
        ShrinkButton.IsEnabled = canShrink;
        FormatButton.IsEnabled = part is not null && !part.IsProtected && part.Volume is not null;
        LabelButton.IsEnabled = part?.Volume is { HasFileSystem: true } labelVol && !labelVol.IsSystem;
        LetterButton.IsEnabled = part?.Volume is { } letterVol && !letterVol.IsSystem;
        DeleteButton.IsEnabled = part is not null && !part.IsProtected;
        BackupButton.IsEnabled = hasDisk && !isRaw;
        RestoreButton.IsEnabled = true;
        RefreshButton.IsEnabled = true;
        ThemeButton.IsEnabled = true;
        DiskList.IsEnabled = true;
        PartitionGrid.IsEnabled = true;
    }

    // ------------------------------------------------------------------ eventos de UI

    private void DiskList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncing || _busy) return;
        if (DiskList.SelectedItem is DiskListItem item)
        {
            _selectedPartition = null;
            _selectedFreeStart = null;
            LoadDisk(item.Disk, null, null, null);
        }
    }

    private void PartitionGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncing) return;
        ApplySelection(PartitionGrid.SelectedItem as PartitionRow);
    }

    private void PartitionGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (_busy) return;
        if (PartitionGrid.SelectedItem is PartitionRow { IsFree: true })
            NewVolumeButton_Click(sender, e);
    }

    private void DiskMap_SegmentClicked(object? sender, MapSegment segment)
    {
        if (_busy) return;
        if (segment.Tag is PartitionRow row) SelectRow(row, syncGrid: true);
    }

    private async void RefreshButton_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        int? disk = _currentDisk?.Number;
        int? part = _selectedPartition?.Number;
        long? free = _selectedFreeStart;
        LogSummaryText.Text = "Nenhuma operação executada nesta sessão.";
        await ReloadAsync(disk, part, free, null);
    }

    // ------------------------------------------------------------------ operações

    private void OnServiceLog(string line)
    {
        try
        {
            Dispatcher.BeginInvoke(new Action(() => AppendLog(line)));
        }
        catch
        {
            // janela fechando
        }
    }

    private void AppendLog(string line)
    {
        LogBox.AppendText(line + Environment.NewLine);
        LogBox.ScrollToEnd();
    }

    private void SetStatus(string text, string brushKey)
    {
        _statusBrushKey = brushKey;
        StatusText.Text = text;
        StatusText.Foreground = ThemeBrush(brushKey);
    }

    private void SetBusy(bool busy, string? status = null)
    {
        _busy = busy;
        BusyBar.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        Mouse.OverrideCursor = busy ? Cursors.Wait : null;
        if (busy)
        {
            SetAllButtonsEnabled(false);
        }
        else
        {
            UpdateButtons();
        }
        if (status is not null) SetStatus(status, "TextSecondary");
    }

    private async Task RunOperationAsync(Func<OperationResult> action, bool clearSelection = false, long? selectStartLba = null, int? selectDiskNumber = null)
    {
        if (_busy) return;
        int? diskNumber = selectDiskNumber ?? _currentDisk?.Number;
        int? partNumber = clearSelection || selectStartLba is not null ? null : _selectedPartition?.Number;
        long? freeStart = clearSelection || selectStartLba is not null ? null : _selectedFreeStart;

        LogBox.Clear();
        LogSummaryText.Text = "Executando operação...";
        SetBusy(true, "Executando operação...");

        OperationResult result;
        try
        {
            result = await Task.Run(action);
        }
        catch (Exception ex)
        {
            result = new OperationResult { Success = false, Message = ex.Message };
            AppendLog($"ERRO: {ex.Message}");
        }

        if (result.Success)
        {
            LogSummaryText.Text = result.Message;
            SetStatus(result.Message, "Success");
        }
        else
        {
            LogSummaryText.Text = "Falhou: " + result.Message;
            SetStatus("Falha na operação: " + result.Message, "Danger");
            SetBusy(false);
            if (_screenshotPath is null)
                MessageBox.Show(this, result.Message, "Lts Particionador win", MessageBoxButton.OK, MessageBoxImage.Error);
            UpdateButtons();
            return;
        }

        SetBusy(false);
        await ReloadAsync(diskNumber, partNumber, freeStart, selectStartLba);
        SetStatus(result.Message, "Success");
    }

    private async void NewVolumeButton_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || _currentDisk is not { } disk || disk.Style == PartitionStyle.Raw) return;
        var alloc = LayoutPlanner.GetAllocatableRegions(disk.FreeRegions, disk.SectorSize);
        if (alloc.Count == 0)
        {
            MessageBox.Show(this, "Não há espaço livre alinhado (mínimo 1 MB) disponível neste disco.", "Novo volume", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        long? preferred = null;
        if (_selectedFreeStart is long freeStart)
        {
            var free = disk.FreeRegions.FirstOrDefault(f => f.StartLba == freeStart);
            if (free is not null)
                preferred = LayoutPlanner.GetAllocatableRegion(free, disk.SectorSize)?.StartLba ?? freeStart;
        }

        var request = Dialogs.ShowNewVolume(this, disk, alloc, preferred);
        if (request is null) return;

        string fsText = request.FileSystem == FileSystemKind.Raw ? "sem formatação" : request.FileSystem.DisplayName();
        string letterText = request.LetterMode switch
        {
            LetterMode.Auto => "letra de unidade automática",
            LetterMode.None => "sem letra de unidade",
            _ => $"letra {request.Letter}:",
        };
        string message =
            $"Criar uma nova partição de {SizeUtil.FormatBytes(request.SizeBytes)} no disco {disk.Number} ({disk.StyleDisplay}) como {fsText} ({letterText})?\n\n" +
            "Um backup da tabela de partições será salvo antes da alteração. Todos os dados na área não alocada serão perdidos.";
        if (MessageBox.Show(this, message, "Confirmar novo volume", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;

        var options = new CreatePartitionOptions
        {
            FreeRegionStartLba = request.RegionStartLba,
            SizeBytes = request.SizeBytes,
            FileSystem = request.FileSystem,
            Label = request.Label,
            LetterMode = request.LetterMode,
            Letter = request.Letter,
            QuickFormat = request.QuickFormat,
        };
        await RunOperationAsync(() => _service.CreatePartition(disk.Number, options), clearSelection: true, selectStartLba: request.RegionStartLba);
    }

    private async void DeleteButton_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || _currentDisk is not { } disk || _selectedPartition is not { } part) return;
        if (part.IsProtected)
        {
            MessageBox.Show(this, "Esta partição é protegida e não pode ser excluída.", "Excluir partição", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        string desc = part.Volume?.DriveLetter is string dl
            ? $"{dl}: ({part.Volume.DisplayLabel})"
            : part.TypeDisplay;
        string message =
            $"Excluir a partição {part.Number} ({desc}, {SizeUtil.FormatBytes(part.Length)}) do disco {disk.Number}?\n\n" +
            "O volume será bloqueado/desmontado, a letra de unidade será removida e todos os dados da partição serão perdidos.\n\n" +
            "Um backup da tabela de partições será salvo antes da exclusão.";
        if (MessageBox.Show(this, message, "Confirmar exclusão", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;
        await RunOperationAsync(() => _service.DeletePartition(disk.Number, part.Number), clearSelection: true);
    }

    private async void ExtendButton_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || _currentDisk is not { } disk || _selectedPartition is not { } part) return;
        var gap = LayoutPlanner.FindAdjacentFreeRegion(part, disk.FreeRegions);
        if (gap is null)
        {
            MessageBox.Show(this, "Não há espaço livre imediatamente após esta partição para estendê-la.", "Estender partição", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var request = Dialogs.ShowExtend(this, disk, part, gap);
        if (request is null) return;

        string detail = request.ByBytes is long by
            ? $"Estender em {SizeUtil.FormatBytes(by)}"
            : "usar todo o espaço livre adjacente";
        string message =
            $"Estender a partição {part.Number} do disco {disk.Number} ({SizeUtil.FormatBytes(part.Length)})?\n\n{detail}.\n\n" +
            "Um backup da tabela será salvo antes. Se o sistema de arquivos não puder ser estendido, a partição será revertida ao tamanho original.";
        if (MessageBox.Show(this, message, "Confirmar extensão", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;
        await RunOperationAsync(() => _service.ExtendPartition(disk.Number, part.Number, request));
    }

    private async void ShrinkButton_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || _currentDisk is not { } disk || _selectedPartition is not { } part) return;
        if (part.Volume is not { IsNtfs: true } vol)
        {
            MessageBox.Show(this, "Somente volumes NTFS podem ser encolhidos por esta ferramenta.", "Encolher partição", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var request = Dialogs.ShowShrink(this, disk, part);
        if (request is null) return;

        string detail = request.ToBytes is long to
            ? $"Novo tamanho: {SizeUtil.FormatBytes(to)}"
            : $"Reduzir em: {SizeUtil.FormatBytes(request.ByBytes ?? 0)}";
        string message =
            $"Encolher a partição {part.Number} do disco {disk.Number} ({SizeUtil.FormatBytes(part.Length)})?\n\n{detail}.\n\n" +
            "O volume NTFS será reduzido antes da partição. Um backup da tabela será salvo antes da alteração.";
        if (MessageBox.Show(this, message, "Confirmar redução", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;
        await RunOperationAsync(() => _service.ShrinkPartition(disk.Number, part.Number, request));
    }

    private async void FormatButton_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || _currentDisk is not { } disk || _selectedPartition is not { } part) return;
        if (part.Volume is null)
        {
            MessageBox.Show(this, "O volume desta partição não foi reconhecido pelo Windows.", "Formatar volume", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var request = Dialogs.ShowFormat(this, disk, part);
        if (request is null) return;

        string message =
            $"Formatar a partição {part.Number} do disco {disk.Number} como {request.FileSystem.DisplayName()}" +
            $"{(request.Label.Length > 0 ? $" com rótulo \"{request.Label}\"" : "")}?\n\n" +
            "Todos os dados do volume serão apagados. Esta ação não pode ser desfeita.";
        if (MessageBox.Show(this, message, "Confirmar formatação", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;
        var options = new FormatOptions { FileSystem = request.FileSystem, Label = request.Label, Quick = request.Quick };
        await RunOperationAsync(() => _service.FormatPartition(disk.Number, part.Number, options));
    }

    private async void LabelButton_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || _currentDisk is not { } disk || _selectedPartition is not { } part || part.Volume is null) return;
        string? label = Dialogs.ShowLabel(this, disk, part);
        if (label is null) return;
        await RunOperationAsync(() => _service.SetLabel(disk.Number, part.Number, label));
    }

    private async void LetterButton_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || _currentDisk is not { } disk || _selectedPartition is not { } part || part.Volume is null) return;
        var request = Dialogs.ShowLetter(this, disk, part);
        if (request is null) return;
        if (request.Letter is char letter)
            await RunOperationAsync(() => _service.SetDriveLetter(disk.Number, part.Number, letter));
        else
            await RunOperationAsync(() => _service.RemoveDriveLetter(disk.Number, part.Number));
    }

    private async void InitButton_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || _currentDisk is not { } disk || disk.Style != PartitionStyle.Raw) return;
        var style = Dialogs.ShowInitialize(this, disk);
        if (style is null) return;

        string message =
            $"Inicializar o disco {disk.Number} ({SizeUtil.FormatBytes(disk.SizeBytes)}) com uma tabela {style}?\n\n" +
            "Uma nova tabela de partições será gravada e todos os dados do disco ficarão inacessíveis.\n\n" +
            "Um backup do início do disco (tabela atual) será salvo antes.";
        if (MessageBox.Show(this, message, "Confirmar inicialização", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;
        await RunOperationAsync(() => _service.InitializeDisk(disk.Number, style.Value), clearSelection: true);
    }

    private async void BackupButton_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || _currentDisk is not { } disk || disk.Style == PartitionStyle.Raw) return;
        await RunOperationAsync(() => _service.BackupDiskTable(disk.Number));
    }

    private async void RestoreButton_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Selecionar backup da tabela de partições",
            Filter = "Backup de tabela (*.bkp)|*.bkp|Todos os arquivos (*.*)|*.*",
            CheckFileExists = true,
        };
        if (Directory.Exists(_service.BackupDirectory))
            dialog.InitialDirectory = _service.BackupDirectory;
        if (dialog.ShowDialog(this) != true) return;

        string file = dialog.FileName;
        TableBackup backup;
        try
        {
            backup = TableBackup.ReadFile(file);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "Não foi possível ler o arquivo de backup:\n\n" + ex.Message, "Restaurar backup", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        string message =
            $"Restaurar a tabela {backup.Style} do disco {backup.DiskNumber} a partir de \"{Path.GetFileName(file)}\"?\n\n" +
            $"Backup criado em {backup.CreatedUtc.ToLocalTime():dd/MM/yyyy HH:mm:ss} • {backup.TotalSectors} setores • {backup.Ranges.Count} intervalo(s).\n\n" +
            "A tabela atual do disco será substituída (um backup dela será salvo antes). Se o disco tiver tamanho diferente do original, a restauração será recusada.";
        if (MessageBox.Show(this, message, "Confirmar restauração", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;
        await RunOperationAsync(() => _service.RestoreBackup(file), clearSelection: true, selectDiskNumber: backup.DiskNumber);
    }
}
