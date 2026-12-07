using Extensions;
using GpScanner.Properties;
using Microsoft.SharePoint.Client;
using Microsoft.Win32;
using Ocr;
using PdfCompressor;
using PdfSharp.Pdf;
using SevenZipExtractor;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Configuration;
using System.Data;
using System.Data.Entity;
using System.Diagnostics;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shell;
using System.Windows.Threading;
using System.Xml.Linq;
using TwainControl;
using WebPWrapper;
using Xceed.Words.NET;
using static Extensions.ExtensionMethods;
using static Extensions.ShellIcon;
using Application = System.Windows.Application;
using File = System.IO.File;
using FlowDirection = System.Windows.FlowDirection;
using InpcBase = Extensions.InpcBase;
using ListBox = System.Windows.Controls.ListBox;
using MessageBox = System.Windows.MessageBox;
using OpenFileDialog = Microsoft.Win32.OpenFileDialog;
using SaveFileDialog = Microsoft.Win32.SaveFileDialog;
using Twainsettings = TwainControl.Properties;

namespace GpScanner.ViewModel;

public class GpScannerViewModel : InpcBase, IDataErrorInfo
{
    public static readonly string ErrorFile = "Error.log";
    public static readonly string ProfileFolder = $"{Path.GetDirectoryName(ConfigurationManager.OpenExeConfiguration(ConfigurationUserLevel.PerUserRoamingAndLocal).FilePath)}";
    public Task Filesavetask;
    public CancellationTokenSource ocrcancellationToken;
    public CancellationTokenSource unindexedfileocrcancellation;
    private const string MinimumVcVersion = "14.21.27702";
    private const int NetFxMinVersion = 461808;
    private static readonly SemaphoreSlim LogSemaphore = new(1, 1);
    private static DispatcherTimer flaganimationtimer;
    private static DispatcherTimer timer;
    private readonly string AppName;
    private readonly string[] drawcontrolimages = [".tiff", ".tif", ".jpg", ".jpe", ".gif", ".jpeg", ".jfif", ".png", ".bmp"];
    private readonly IdleTimeIndexer ıdleTimeIndexer;
    private readonly string[] sqlitedangerouscommands = ["truncate", "drop", "alter", "delete"];
    private int cycleIndex;
    private GridLength mainWindowDocumentGuiControlLength = new(1, GridUnitType.Star);
    private GridLength mainWindowGuiControlLength = new(3, GridUnitType.Star);
    private Size selectedCompressorProfile;
    private Size selectedSize;
    private CancellationTokenSource zipfilecancellationToken;

    public GpScannerViewModel(IWindowService windowService, IScannerService scannerService, ITwainService twainService)
    {
        WindowService = windowService;
        TwainCtrl = twainService.TwainCtrl;
        ScannerService = scannerService;
        CreateEmptySqliteDatabaseAsync();
        RegisterSimplePdfFileWatcher();
        TesseractViewModel = new TesseractViewModel(windowService, twainService);
        TranslateViewModel = new TranslateViewModel();
        Settings.Default.PropertyChanged += Default_PropertyChanged;
        PropertyChanged += GpScannerViewModel_PropertyChanged;
        AppName = windowService?.GetFirstWindow()?.Title;
        LoadFiles = new RelayCommand<object>(
            async parameter =>
            {
                SearchProgressIndeterminate = true;
                try
                {
                    List<Scanner> data = await Task.Run(
                        () =>
                        {
                            using AppDbContext context = new();
                            List<string> fileNames = [.. context.Data?.AsNoTracking().Select(z => z.FileName)];
                            ConcurrentBag<Scanner> result = [];
                            _ = Parallel.ForEach(
                                fileNames,
                                new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount },
                                file =>
                                {
                                    if (!File.Exists(file))
                                    {
                                        return;
                                    }

                                    FileInfo fi = new(file);

                                    result.Add(new Scanner { FileName = file, FolderName = fi.Directory?.Name, FileSize = fi.Length / 1048576f });
                                });

                            return result.OrderBy(x => x.FileName, new StrCmpLogicalComparer()).ToList();
                        });

                    Dosyalar = [with(data)];
                    OnPropertyChanged(nameof(AramaMetni));
                    FileLoadProgress = 1;
                }
                finally
                {
                    SearchProgressIndeterminate = false;
                }
            },
            parameter => true);
        LoadFiles.Execute(null);
        SeçiliDil = !string.IsNullOrWhiteSpace(Settings.Default.DefaultLang) ? Settings.Default.DefaultLang : "TÜRKÇE";
        BaşlangıçTarihi = BitişTarihi = DateTime.Today;
        SelectedSize = Settings.Default.PreviewIndex;
        GenerateAnimationTimer();
        GenerateJumpList();
        LoadRemainder = new RelayCommand<object>(async parameter => await LoadRemainderDatas(), parameter => true);
        LoadRemainder.Execute(null);
        ıdleTimeIndexer = new(this, Settings.Default.IdleMinuteIndex);
        RunIdleIndexOperation();
        RegisterSti = new RelayCommand<object>(parameter => StillImageHelper.Register(), parameter => IsAdministrator);

        UnRegisterSti = new RelayCommand<object>(parameter => StillImageHelper.Unregister(), parameter => IsAdministrator);

        SearchDocument = new RelayCommand<object>(
            async parameter =>
            {
                SearchProgressIndeterminate = true;
                try
                {
                    string search = AramaMetni;
                    string searchLower = search.ToLowerInvariant();

                    HashSet<string> supportedExtensions = SupportedExtensions.FileCategories?.SelectMany(z => z.Extensions).Where(x => x.IsChecked).Select(x => x.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    HashSet<string> fileContentMatches = await Task.Run(
                        () =>
                        {
                            using AppDbContext context = new();
                            return context.Data.AsNoTracking().Where(z => z.FileContent != null && z.FileContent.ToLower().Contains(searchLower)).Select(z => z.FileName).ToHashSet(StringComparer.OrdinalIgnoreCase);
                        });

                    List<Scanner> filtered = Dosyalar?.Where(
                        scanner =>
                        {
                            string fileName = scanner.FileName;

                            string extension = Path.GetExtension(fileName);

                            if (supportedExtensions?.Contains(extension) == false)
                            {
                                return false;
                            }

                            bool nameMatch = Path.GetFileNameWithoutExtension(fileName).IndexOf(search, StringComparison.CurrentCultureIgnoreCase) >= 0;

                            bool contentMatch = fileContentMatches.Contains(fileName);

                            bool archiveMatch = ExistsInArchive(fileName, Settings.Default.SearchInArchiveFiles, Settings.Default.SearchInArchiveFileLimit * 1_048_576);

                            return nameMatch || contentMatch || archiveMatch;
                        })
                    .ToList();

                    ICollectionView view = MainWindow.cvs.View;
                    if (view is not null)
                    {
                        HashSet<Scanner> lookupHash = [.. filtered];
                        view.Filter = o => o is Scanner s && lookupHash.Contains(s);
                    }
                    fileContentMatches = null;
                    filtered = null;

                    DrawFileSizeGraph(Settings.Default.ShowFileSizeGraph);
                    if (Settings.Default.ShowSuggestions)
                    {
                        AddToSearchListoryList();
                    }
                }
                finally
                {
                    SearchProgressIndeterminate = false;
                }

            },
            parameter => !string.IsNullOrWhiteSpace(AramaMetni) && !SearchProgressIndeterminate && !SupportedExtensions.NoneItemChecked);

        PdfBirleştir = new RelayCommand<object>(
            async parameter =>
            {
                if (Keyboard.Modifiers == ModifierKeys.Alt)
                {
                    await Task.Run(
                        async () =>
                        {
                            List<string> pdffilelist = [.. Dosyalar.Where(z => z.Seçili && string.Equals(Path.GetExtension(z.FileName), ".pdf", StringComparison.OrdinalIgnoreCase)).Select(z => z.FileName)];
                            string savefilename = PdfGeneration.GetPdfScanPath();
                            pdffilelist.ToArray().MergePdf().Save(savefilename);
                            FileInfo fi = new(savefilename);
                            Scanner scanner = new() { FileName = savefilename, FolderName = fi?.Directory?.Name, FileSize = fi.Length / 1048576F };
                            await Application.Current?.Dispatcher?.InvokeAsync(() => Dosyalar?.Add(scanner));
                        });
                    return;
                }

                SaveFileDialog saveFileDialog = new() { Filter = "Pdf Dosyası(*.pdf)|*.pdf", FileName = Translation.GetResStringValue("MERGE") };
                if (saveFileDialog.ShowDialog() == true)
                {
                    try
                    {
                        await Task.Run(
                            () =>
                            {
                                List<string> pdffilelist = [.. Dosyalar.Where(z => z.Seçili && string.Equals(Path.GetExtension(z.FileName), ".pdf", StringComparison.OrdinalIgnoreCase)).Select(z => z.FileName)];
                                pdffilelist.ToArray().MergePdf().Save(saveFileDialog.FileName);
                            });
                    }
                    catch (Exception ex)
                    {
                        throw new ArgumentException(ex?.Message);
                    }
                }
            },
            parameter =>
            {
                CheckedPdfCount = Dosyalar?.Count(z => z.Seçili && string.Equals(Path.GetExtension(z.FileName), ".pdf", StringComparison.OrdinalIgnoreCase)) ?? 0;
                return CheckedPdfCount > 1;
            });

        PdfZipBirleştir = new RelayCommand<object>(
            async parameter =>
            {
                SaveFileDialog saveFileDialog = new() { Filter = "Zip Dosyası(*.zip)|*.zip", FileName = Translation.GetResStringValue("MERGE") };
                if (saveFileDialog.ShowDialog() != true)
                {
                    return;
                }
                zipfilecancellationToken = new CancellationTokenSource();
                List<string> filelist = [.. Dosyalar.Where(z => File.Exists(z.FileName) && z.Seçili).Select(z => z.FileName)];
                ScannerService.GetScanner().ProgressState = TaskbarItemProgressState.Normal;
                await SimpleArchiveViewer.ZipCompress(filelist, saveFileDialog.FileName, new Progress<double>(progress => ZipProgress = ScannerService.GetScanner().PdfSaveProgressValue = progress), zipfilecancellationToken, UseLzma);
            },
            parameter => Dosyalar?.Count(z => z.Seçili) > 0);

        OcrPage = new RelayCommand<object>(
            async parameter =>
            {
                if (parameter is not ObservableCollection<ScannedImage> bitmapFrames || !bitmapFrames.Any(z => z.Seçili))
                {
                    return;
                }

                OcrIsBusy = true;
                List<string> accumulatedText = [];

                int i = 0;
                int count = bitmapFrames.Count(z => z.Seçili);
                foreach (ScannedImage bitmapFrame in bitmapFrames.Where(z => z.Seçili).ToList())
                {
                    byte[] imgdata = bitmapFrame.Resim.ToTiffJpegByteArray(Format.Jpg);
                    ObservableCollection<OcrData> scannedText = await imgdata.OcrAsync(Settings.Default.DefaultTtsLang);

                    if (scannedText is not null)
                    {
                        accumulatedText.AddRange(scannedText.Select(z => z.Text));
                    }

                    if (DetectBarCode)
                    {
                        string barcode = await GetBarcodeFromBitmapFrame(bitmapFrame?.Resim);
                        if (barcode is not null)
                        {
                            BarcodeList.Add(barcode);
                        }
                    }
                    OcrPageCount = (i + 1) / (double)count;
                    imgdata = null;
                    i++;
                }

                if (accumulatedText.Any())
                {
                    TranslateViewModel.Metin = string.Join(" ", accumulatedText);
                }

                OcrIsBusy = false;
            },
            parameter => !string.IsNullOrWhiteSpace(Settings.Default.DefaultTtsLang) && parameter is ObservableCollection<ScannedImage> bitmapFrames && bitmapFrames.Any(z => z.Seçili));

        OcrPdfThumbnailPage = new RelayCommand<object>(
            async parameter =>
            {
                if (parameter is not PdfViewer.PdfViewer pdfviewer || !PdfViewer.PdfViewer.IsValidPdfFile(pdfviewer.PdfFilePath))
                {
                    return;
                }
                OcrIsBusy = true;
                bool altkeypressed = Keyboard.Modifiers == ModifierKeys.Alt;
                using PdfDocument pdfDocument = await TwainCtrl.PdfImportViewer.GenerateOcredPdfPage(pdfviewer.PdfFilePath, pdfviewer.Dpi, Settings.Default.DefaultTtsLang, null, !altkeypressed, Math.Max(1, Environment.ProcessorCount / 3));
                pdfDocument.Save(pdfviewer.PdfFilePath);
                using PdfiumViewer.PdfDocument Document = PdfiumViewer.PdfDocument.Load(pdfviewer.PdfFilePath);
                StringBuilder alltext = new();
                for (int i = 0; i < Document.PageCount; i++)
                {
                    _ = alltext.AppendLine(Document.GetPdfText(i));
                }
                using (AppDbContext context = new())
                {
                    _ = context.Data.Add(new Data { FileName = pdfviewer.PdfFilePath, FileContent = alltext.ToString() });
                    _ = context.SaveChanges();
                }
                OcrIsBusy = false;
            },
            parameter => !string.IsNullOrWhiteSpace(Settings.Default.DefaultTtsLang) && (Settings.Default.ThumbMultipleOcrEnabled || !OcrIsBusy));

        UnindexedFileOcr = new RelayCommand<object>(
            async parameter =>
            {
                if (parameter is not UnindexedData unIndexedData || !File.Exists(unIndexedData.FileName))
                {
                    return;
                }
                OcrIsBusy = true;
                try
                {
                    string ocrText = await ProcessFileAsync(unIndexedData.FileName);
                    await SaveOcrTextToFileAsync(unIndexedData.FileName, ocrText);
                    _ = (UnIndexedFiles?.Remove(unIndexedData));
                }
                catch (Exception ex)
                {
                    unIndexedData.HasError = true;
                    unIndexedData.Error = ex?.Message;
                    await WriteToLogFile($@"{ProfileFolder}\{ErrorFile}", ex?.Message);
                }
                finally
                {
                    OcrIsBusy = false;
                    GC.Collect();
                }
                if (Shutdown)
                {
                    TwainControl.Shutdown.DoExitWin(TwainControl.Shutdown.EWX_SHUTDOWN);
                }
            },
            parameter => !OcrIsBusy && parameter is UnindexedData unindexedData && File.Exists(unindexedData.FileName) && !string.IsNullOrWhiteSpace(Settings.Default.DefaultTtsLang));

        UnindexedAllFilesOcr = new RelayCommand<object>(
            async parameter =>
            {
                SemaphoreSlim semaphore = new(Settings.Default.BatchOcrProcessorCount);
                OcrIsBusy = true;
                unindexedfileocrcancellation = new CancellationTokenSource();
                try
                {
                    ICollectionView filteredView = UnindexedFilesDialogView.cvs?.View;
                    List<UnindexedData> items = filteredView?.Cast<UnindexedData>().ToList() ?? [];
                    int i = 1;
                    List<Task> tasks = [];
                    foreach (UnindexedData item in items)
                    {
                        await semaphore.WaitAsync(unindexedfileocrcancellation.Token);
                        if (unindexedfileocrcancellation?.IsCancellationRequested == true)
                        {
                            _ = semaphore.Release();
                            break;
                        }
                        tasks.Add(
                            Task.Run(
                                async () =>
                                {
                                    try
                                    {
                                        unindexedfileocrcancellation.Token.ThrowIfCancellationRequested();
                                        string ocrText = await ProcessFileAsync(item.FileName, unindexedfileocrcancellation.Token);
                                        await SaveOcrTextToFileAsync(item.FileName, ocrText);
                                        Application.Current?.Dispatcher?.Invoke(
                                        () =>
                                        {
                                            _ = (UnIndexedFiles?.Remove(item));
                                            IndexedFileCount = i++;
                                        });
                                    }
                                    catch (OperationCanceledException)
                                    {
                                    }
                                    catch (Exception ex)
                                    {
                                        item.HasError = true;
                                        item.Error = ex.Message;
                                    }
                                    finally
                                    {
                                        _ = semaphore.Release();
                                    }
                                },
                                unindexedfileocrcancellation.Token));
                    }
                    await Task.WhenAll(tasks);
                }
                catch (OperationCanceledException)
                {
                }
                finally
                {
                    OcrIsBusy = false;
                    semaphore.Dispose();
                    unindexedfileocrcancellation = null;
                    GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, false, true);
                    if (Shutdown)
                    {
                        TwainControl.Shutdown.DoExitWin(TwainControl.Shutdown.EWX_SHUTDOWN);
                    }
                }
            },
            parameter => !OcrIsBusy && UnIndexedFiles?.Count > 0 && !string.IsNullOrWhiteSpace(Settings.Default.DefaultTtsLang));

        WordOcrPdfThumbnailPage = new RelayCommand<object>(
            async parameter =>
            {
                if (parameter is not PdfViewer.PdfViewer pdfviewer || !PdfViewer.PdfViewer.IsValidPdfFile(pdfviewer.PdfFilePath))
                {
                    return;
                }
                byte[] filedata = await PdfViewer.PdfViewer.ReadAllFileAsync(pdfviewer.PdfFilePath);
                if (filedata is null)
                {
                    return;
                }
                OcrIsBusy = true;
                ObservableCollection<OcrData> ocrdata;
                using MemoryStream ms = await PdfViewer.PdfViewer.ConvertToImgStreamAsync(filedata, pdfviewer.Sayfa, Twainsettings.Settings.Default.ImgLoadResolution);
                ocrdata = await ms.ToArray().OcrAsync(Settings.Default.DefaultTtsLang, true);
                OcrIsBusy = false;
                filedata = null;
                SaveFileDialog saveFileDialog = new() { Filter = "Docx Dosyası(*.docx)|*.docx", FileName = Translation.GetResStringValue("FILE") };
                if (saveFileDialog.ShowDialog() == true)
                {
                    using DocX document = WriteDocxFile(ocrdata, saveFileDialog.FileName);
                    document.Save(saveFileDialog.FileName);
                }
                ocrdata = null;
            },
            parameter => !string.IsNullOrWhiteSpace(Settings.Default.DefaultTtsLang) && !OcrIsBusy);

        OpenOriginalFile = new RelayCommand<object>(
            parameter =>
            {
                if (parameter is not string filepath)
                {
                    return;
                }

                if (Keyboard.Modifiers == ModifierKeys.Alt)
                {
                    ExploreFile.Execute(filepath);
                    return;
                }

                if (Keyboard.Modifiers == ModifierKeys.Shift)
                {
                    TwainCtrl.GotoPage(filepath);
                    return;
                }

                DocumentViewerWindow documentViewerWindow = new();
                if (documentViewerWindow.DataContext is DocumentViewerModel documentViewerModel)
                {
                    documentViewerModel.FilePath = filepath;
                    documentViewerWindow.Icon = GetFileIconBySize(filepath, SizeType.large);
                    documentViewerWindow.Show();
                    documentViewerWindow.Lb?.ScrollIntoView(filepath);
                    if (!RecentFiles.Contains(filepath))
                    {
                        RecentFiles.Add(filepath);
                    }
                }
            },
            parameter => parameter is string filepath && File.Exists(filepath));

        ChangeDataFolder = new RelayCommand<object>(
            parameter =>
            {
                OpenFileDialog openFileDialog = new() { Filter = "SqLite Database(*.db)|*.db", FileName = "Data.db" };
                if (openFileDialog.ShowDialog() == true)
                {
                    Settings.Default.DatabaseFile = openFileDialog.FileName;
                    Settings.Default.Save();
                }
            },
            parameter => true);

        LoadUnindexedFiles = new RelayCommand<object>(
            async parameter =>
            {
                UnIndexedFiles = await GetUnindexedFileData();
                ShowUnindexedFileWarn = UnIndexedFiles?.Count > Settings.Default.UnindexedFileCount;
                ShowUnindexedFileWarn = false;
            },
            parameter => true);

        Tümünüİşaretle = new RelayCommand<object>(
            parameter =>
            {
                foreach (Scanner item in Dosyalar)
                {
                    item.Seçili = false;
                }

                if (Keyboard.Modifiers == ModifierKeys.Alt)
                {
                    foreach (Scanner item in Dosyalar.Where(z => File.Exists(z.FileName)))
                    {
                        item.Seçili = true;
                    }

                    return;
                }

                foreach (Scanner item in MainWindow.cvs.View.OfType<Scanner>().Where(z => File.Exists(z.FileName) && Path.GetExtension(z.FileName.ToLowerInvariant()) == ".pdf"))
                {
                    item.Seçili = true;
                }
            },
            parameter => Dosyalar?.Count > 0);

        TümününİşaretiniKaldır = new RelayCommand<object>(
            parameter =>
            {
                if (Keyboard.Modifiers == ModifierKeys.Alt)
                {
                    foreach (Scanner item in Dosyalar)
                    {
                        item.Seçili = false;
                    }

                    return;
                }

                foreach (Scanner item in MainWindow.cvs.View)
                {
                    item.Seçili = false;
                }
            },
            parameter => Dosyalar?.Count > 0);

        Tersiniİşaretle = new RelayCommand<object>(
            parameter =>
            {
                if (Keyboard.Modifiers == ModifierKeys.Alt)
                {
                    foreach (Scanner item in Dosyalar.Where(z => File.Exists(z.FileName)))
                    {
                        item.Seçili = !item.Seçili;
                    }

                    return;
                }

                foreach (Scanner item in MainWindow.cvs.View.OfType<Scanner>().Where(z => Path.GetExtension(z.FileName.ToLowerInvariant()) == ".pdf"))
                {
                    item.Seçili = !item.Seçili;
                }
            },
            parameter => Dosyalar?.Count > 0);

        ExploreFile =
            new RelayCommand<object>(parameter => OpenFolderAndSelectItem(Path.GetDirectoryName(parameter as string), Path.GetFileName(parameter as string)), parameter => true);

        GridSplitterMouseDoubleClick =
            new RelayCommand<object>(
            parameter =>
            {
                MainWindowDocumentGuiControlLength = new GridLength(1, GridUnitType.Star);
                MainWindowGuiControlLength = new GridLength(3, GridUnitType.Star);
            },
            parameter => true);

        GridSplitterMouseRightButtonDown =
            new RelayCommand<object>(
            parameter =>
            {
                MainWindowDocumentGuiControlLength = new GridLength(0, GridUnitType.Star);
                MainWindowGuiControlLength = new GridLength(1, GridUnitType.Star);
            },
            parameter => true);

        CheckUpdate = new RelayCommand<object>(
            parameter =>
            {
                FileVersionInfo version = FileVersionInfo.GetVersionInfo(Process.GetCurrentProcess().MainModule.FileName);
                _ = Process.Start($@"{AppDomain.CurrentDomain.BaseDirectory}\twux32.exe", $"https://github.com/goksenpasli/GpScanner/releases/download/{version.FileMajorPart}.{version.FileMinorPart}/GpScanner-Setup.txt");
                Settings.Default.LastCheckDate = DateTime.Now;
                Settings.Default.Save();
            },
            parameter => Policy.CheckPolicy(nameof(CheckUpdate)));

        SavePatchProfile = new RelayCommand<object>(
            parameter =>
            {
                string profile = $"{PatchTag}|{PatchFileName}";
                _ = Settings.Default.PatchCodes.Add(profile);
                Settings.Default.Save();
                Settings.Default.Reload();
            },
            parameter => !string.IsNullOrWhiteSpace(PatchFileName) && !string.IsNullOrWhiteSpace(PatchTag) && !Settings.Default.PatchCodes.Cast<string>().Select(z => z.Split('|')[0]).Contains(PatchTag) && TwainCtrl.FileNameValid(PatchFileName));

        AddAdditionalIndexFolder = new RelayCommand<object>(
            parameter =>
            {
                string folderpath = FolderDialog.SelectFolder($"{Translation.GetResStringValue("GRAPHFOLDER")}\n{Translation.GetResStringValue("UNINDEXED")}", null);
                if (!string.IsNullOrEmpty(folderpath) && !Settings.Default.AdditionalIndexFolders.Contains(folderpath))
                {
                    _ = Settings.Default.AdditionalIndexFolders.Add(folderpath);
                    Settings.Default.Save();
                    Settings.Default.Reload();
                    ExtendedMessageBox extendedMessageBox = new();
                    extendedMessageBox.ShowDialog(windowService.GetActiveWindow(), $"{Translation.GetResStringValue("RESTARTAPP")}\n{Translation.GetResStringValue("INDEXREMOVEWARN")}", AppName);
                }
            },
            parameter => true);

        RemoveAdditionalIndexFolder = new RelayCommand<object>(
            parameter =>
            {
                if (MessageBox.Show($"{Translation.GetResStringValue("DELETE")}", AppName, MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes)
                {
                    string folderpath = parameter as string;
                    Settings.Default.AdditionalIndexFolders?.Remove(folderpath);
                    Settings.Default.Save();
                    Settings.Default.Reload();
                }
            },
            parameter => Settings.Default.AdditionalIndexFolders?.Count > 0);

        RemoveSearchHistory = new RelayCommand<object>(
            parameter =>
            {
                if (MessageBox.Show($"{Translation.GetResStringValue("DELETE")}", AppName, MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes)
                {
                    string historydata = parameter as string;
                    Settings.Default.FileSearchHistory?.Remove(historydata);
                    Settings.Default.Save();
                    Settings.Default.Reload();
                }
            },
            parameter => Settings.Default.FileSearchHistory?.Count > 0);

        UploadSharePoint = new RelayCommand<object>(
            parameter =>
            {
                if (parameter is Scanner scanner && File.Exists(scanner.FileName))
                {
                    using ClientContext clientContext = new(Settings.Default.SharePointUrl);
                    clientContext.Credentials = new NetworkCredential(Settings.Default.SharePointUserName, Settings.Default.SharePointUserPassword.Decrypt());
                    FileCreationInformation fileCreationInformation = new() { Url = Path.GetFileName(scanner.FileName), Overwrite = true, Content = File.ReadAllBytes(scanner.FileName) };
                    Web web = clientContext.Web;
                    List list = web.Lists.GetByTitle(Settings.Default.SharePointLibraryName);
                    _ = list.RootFolder.Files.Add(fileCreationInformation);
                    clientContext.ExecuteQuery();
                }
            },
            parameter => !string.IsNullOrWhiteSpace(Settings.Default.SharePointLibraryName) && IsValidHttpAddress(Settings.Default.SharePointUrl));

        SaveQrImage = new RelayCommand<object>(
            parameter =>
            {
                SaveFileDialog saveFileDialog = new() { Filter = "Png Resmi (*.png)|*.png", FileName = "QR" };
                if (saveFileDialog.ShowDialog() == true)
                {
                    BitmapFrame bitmapFrame = BitmapFrame.Create(parameter as WriteableBitmap);
                    bitmapFrame.Freeze();
                    File.WriteAllBytes(saveFileDialog.FileName, bitmapFrame.ToTiffJpegByteArray(Format.Png));
                }
            },
            parameter => parameter is WriteableBitmap writeableBitmap && writeableBitmap is not null);

        RemovePatchProfile = new RelayCommand<object>(
            parameter =>
            {
                Settings.Default.PatchCodes.Remove(parameter as string);
                PatchProfileName = null;
                Settings.Default.Save();
                Settings.Default.Reload();
                if (Settings.Default.PatchCodes.Count == 0)
                {
                    PatchFileName = null;
                    PatchTag = null;
                }
            },
            parameter => true);

        ModifyGridWidth = new RelayCommand<object>(
            parameter =>
            {
                switch (parameter)
                {
                    case "0":
                        MainWindowDocumentGuiControlLength = new GridLength(1, GridUnitType.Star);
                        MainWindowGuiControlLength = new GridLength(3, GridUnitType.Star);
                        return;

                    case "1":
                        MainWindowDocumentGuiControlLength = new GridLength(1, GridUnitType.Star);
                        MainWindowGuiControlLength = new GridLength(0, GridUnitType.Star);
                        return;
                }
            },
            parameter => true);

        SetBatchFolder = new RelayCommand<object>(
            parameter =>
            {
                string path = FolderDialog.SelectFolder($"{Translation.GetResStringValue("GRAPHFOLDER")}\n{string.Join(" ", BatchSupportedExtensions?.BatchImageFileExtensions.Where(z => z.Checked).Select(z => z.Name))}", null);
                if (!string.IsNullOrEmpty(path))
                {
                    BatchFolder = path;
                    BatchFolderFileCount = FastFileSearch.EnumerateFilepaths(BatchFolder).Count(file => BatchSupportedExtensions?.BatchImageFileExtensions.Any(z => z.Checked && z.Name == Path.GetExtension(file).ToLowerInvariant()) == true);
                }
            },
            parameter => !string.IsNullOrWhiteSpace(Settings.Default.DefaultTtsLang));

        SetBatchSaveFolder = new RelayCommand<object>(
            parameter =>
            {
                string path = FolderDialog.SelectFolder($"{Translation.GetResStringValue("PDFFOLDER")}", null);
                if (!string.IsNullOrEmpty(path))
                {
                    Settings.Default.BatchSaveFolder = path;
                }
            },
            parameter => !string.IsNullOrWhiteSpace(Settings.Default.DefaultTtsLang));

        BatchFolderTümünüİşaretle = new RelayCommand<object>(
            parameter =>
            {
                foreach (TessFiles item in BatchFolderProcessedFileList)
                {
                    item.Checked = true;
                }
            },
            parameter => BatchFolderProcessedFileList?.Count > 0);

        BatchFolderTümünüİşaretiniKaldır = new RelayCommand<object>(
            parameter =>
            {
                foreach (TessFiles item in BatchFolderProcessedFileList)
                {
                    item.Checked = false;
                }
            },
            parameter => BatchFolderProcessedFileList?.Count > 0);

        BatchFolderTümünüKaydet = new RelayCommand<object>(
            parameter =>
            {
                BatchFolderTümünüİşaretle.Execute(null);
                BatchMergeSelectedFiles.Execute(null);
            },
            parameter => BatchFolderProcessedFileList?.Count > 0);

        BatchFolderTümünüSil = new RelayCommand<object>(
            parameter =>
            {
                SelectedBatchFile = null;
                BatchFolderProcessedFileList?.Clear();
            },
            parameter => BatchFolderProcessedFileList?.Count > 0);

        SetBatchWatchFolder = new RelayCommand<object>(
            parameter =>
            {
                string path = FolderDialog.SelectFolder($"{Translation.GetResStringValue("BATCHDESC")}", null);
                if (string.IsNullOrEmpty(path))
                {
                    return;
                }
                if (path == Twainsettings.Settings.Default.AutoFolder)
                {
                    BatchDialogOpen = false;
                    ExtendedMessageBox extendedMessageBox = new();
                    extendedMessageBox.ShowDialog(windowService.GetFirstWindow(), $"{Translation.GetResStringValue("AUTOPATH")} {Translation.GetResStringValue("NO ACTION")}", AppName);
                    return;
                }
                Settings.Default.BatchFolder = path;
                Settings.Default.Save();
            },
            parameter => !string.IsNullOrWhiteSpace(Settings.Default.DefaultTtsLang));

        StartPdfBatch = new RelayCommand<object>(
            async parameter =>
            {
                try
                {
                    if (Filesavetask?.IsCompleted == false)
                    {
                        ExtendedMessageBox extendedMessageBox = new();
                        extendedMessageBox.ShowDialog(windowService.GetFirstWindow(), Translation.GetResStringValue("TASKSRUNNING"), AppName);
                        return;
                    }
                    BatchFolderProcessedFileList = [];
                    ConcurrentBag<TessFiles> tempResults = [];
                    InitializeBatchFiles(out List<string> files, out int slicecount, out Scanner scanner, out List<Task> Tasks);
                    GC.Collect();
                    foreach (List<string> item in TwainCtrl.ChunkBy(files, slicecount))
                    {
                        BatchTxtOcr batchTxtOcr = new();
                        Paper paper = ToolBox.Paper;
                        Task task = Task.Run(
                            async () =>
                            {
                                for (int i = 0; i < item.Count; i++)
                                {
                                    try
                                    {
                                        if (ocrcancellationToken?.IsCancellationRequested == false)
                                        {
                                            string pdffile = Path.ChangeExtension(item.ElementAtOrDefault(i), ".pdf");
                                            ObservableCollection<OcrData> scannedText = scanner?.ApplyPdfSaveOcr == true ? item.ElementAtOrDefault(i).GetOcrData(Settings.Default.DefaultTtsLang) : null;

                                            batchTxtOcr.ProgressValue = (i + 1) / (double)item.Count;
                                            batchTxtOcr.FilePath = Path.GetFileName(item.ElementAtOrDefault(i));
                                            if (Settings.Default.PdfBatchCompress)
                                            {
                                                BitmapFrame bitmapframe = BitmapFrame.Create(new Uri(item.ElementAtOrDefault(i)));
                                                bitmapframe?.Freeze();
                                                using PdfDocument pdfdocument = bitmapframe?.GeneratePdf(scannedText, Format.Jpg, paper, Twainsettings.Settings.Default.JpegQuality, Twainsettings.Settings.Default.ImgLoadResolution);
                                                pdfdocument.Save(pdffile);
                                            }
                                            else
                                            {
                                                using PdfDocument pdfdocument = item.ElementAtOrDefault(i).GeneratePdf(paper, scannedText);
                                                pdfdocument.Save(pdffile);
                                            }
                                            string file = Path.ChangeExtension(item.ElementAtOrDefault(i), ".pdf");
                                            tempResults.Add(new TessFiles() { Name = file });
                                            scanner.PdfSaveProgressValue = (BatchTxtOcrs?.Sum(z => z.ProgressValue) / Tasks.Count) ?? 0;
                                        }
                                    }
                                    catch (Exception ex)
                                    {
                                        await LogErrorAsync(ex);
                                    }
                                }
                            },
                            ocrcancellationToken.Token);
                        BatchTxtOcrs.Add(batchTxtOcr);
                        Tasks.Add(task);
                    }

                    BatchDialogOpen = true;
                    Filesavetask = Task.WhenAll(Tasks);
                    await Filesavetask;
                    BatchFolderProcessedFileList = OrderBatchFiles([.. tempResults]);
                    scanner.PdfSaveProgressValue = 0;
                    BatchTxtOcrs?.Clear();
                }
                finally
                {
                    if (Filesavetask?.IsCompleted == true && Shutdown)
                    {
                        TwainControl.Shutdown.DoExitWin(TwainControl.Shutdown.EWX_SHUTDOWN);
                    }
                }
            },
            parameter => !string.IsNullOrWhiteSpace(BatchFolder) && !string.IsNullOrWhiteSpace(Settings.Default.DefaultTtsLang));

        BatchMergeSelectedFiles = new RelayCommand<object>(
            async parameter =>
            {
                string[] files = [.. BatchFolderProcessedFileList.Where(z => z.Checked).Select(z => z.Name)];
                if (files.All(z => File.Exists(z)))
                {
                    await files.SavePdfFilesAsync();
                }
                GC.Collect();
            },
            parameter => BatchFolderProcessedFileList?.Any(z => z.Checked) == true);

        CancelBatchOcr = new RelayCommand<object>(
            parameter =>
            {
                if (MessageBox.Show($"{Translation.GetResStringValue("TRANSLATEPENDING")}\n{Translation.GetResStringValue("RESET")}", AppName, MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes)
                {
                    ocrcancellationToken?.Cancel();
                    BatchTxtOcrs = null;
                }
                GC.Collect();
            },
            parameter => BatchTxtOcrs?.Count > 0);

        StartTxtBatch = new RelayCommand<object>(
            async parameter =>
            {
                try
                {
                    if (Filesavetask?.IsCompleted == false)
                    {
                        ExtendedMessageBox extendedMessageBox = new();
                        extendedMessageBox.ShowDialog(windowService.GetFirstWindow(), Translation.GetResStringValue("TASKSRUNNING"), AppName);
                        return;
                    }

                    InitializeBatchFiles(out List<string> files, out int slicecount, out Scanner scanner, out List<Task> Tasks);
                    GC.Collect();
                    foreach (List<string> item in TwainCtrl.ChunkBy(files, slicecount))
                    {
                        BatchTxtOcr batchTxtOcr = new();
                        Task task = Task.Run(
                            async () =>
                            {
                                for (int i = 0; i < item.Count; i++)
                                {
                                    try
                                    {
                                        if (ocrcancellationToken?.IsCancellationRequested == false)
                                        {
                                            string image = item[i];
                                            string txtfile = Path.ChangeExtension(image, ".txt");
                                            string content = string.Join(" ", image.GetOcrData(Settings.Default.DefaultTtsLang).Select(z => z.Text));
                                            File.WriteAllText(txtfile, content);
                                            batchTxtOcr.ProgressValue = (i + 1) / (double)item.Count;
                                            scanner.PdfSaveProgressValue = (BatchTxtOcrs?.Sum(z => z.ProgressValue) / Tasks.Count) ?? 0;
                                            batchTxtOcr.FilePath = Path.GetFileName(image);
                                        }
                                    }
                                    catch (Exception ex)
                                    {
                                        await LogErrorAsync(ex);
                                    }
                                }
                            },
                            ocrcancellationToken.Token);
                        BatchTxtOcrs.Add(batchTxtOcr);
                        Tasks.Add(task);
                    }

                    BatchDialogOpen = true;
                    Filesavetask = Task.WhenAll(Tasks);
                    await Filesavetask;
                    scanner.PdfSaveProgressValue = 0;
                    BatchTxtOcrs?.Clear();
                }
                finally
                {
                    if (Filesavetask?.IsCompleted == true && Shutdown)
                    {
                        TwainControl.Shutdown.DoExitWin(TwainControl.Shutdown.EWX_SHUTDOWN);
                    }
                }
            },
            parameter => !string.IsNullOrWhiteSpace(BatchFolder) && !string.IsNullOrWhiteSpace(Settings.Default.DefaultTtsLang));

        ResetSettings = new RelayCommand<object>(
            parameter =>
            {
                if (MessageBox.Show($"{Translation.GetResStringValue("SETTİNGS")} {Translation.GetResStringValue("RESET")}", AppName, MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes)
                {
                    Twainsettings.Settings.Default.Reset();
                    Settings.Default.Reset();
                    ExtendedMessageBox extendedMessageBox = new();
                    extendedMessageBox.ShowDialog(windowService.GetActiveWindow(), Translation.GetResStringValue("RESTARTAPP"), AppName);
                }
            });

        CancelOcr = new RelayCommand<object>(parameter => Ocr.Ocr.ocrcancellationToken?.Cancel());

        CancelZipFile = new RelayCommand<object>(
            parameter =>
            {
                if (MessageBox.Show($"{Translation.GetResStringValue("COMPRESS")} {Translation.GetResStringValue("STOP")}", AppName, MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes)
                {
                    zipfilecancellationToken?.Cancel();
                }
            },
            parameter => zipfilecancellationToken?.IsCancellationRequested == false);

        CancelUnindexedBatchOcr = new RelayCommand<object>(parameter => unindexedfileocrcancellation?.Cancel(), parameter => unindexedfileocrcancellation?.IsCancellationRequested == false);

        DateBack = new RelayCommand<object>(
            parameter =>
            {
                if (Keyboard.Modifiers == ModifierKeys.Alt)
                {
                    TimeSpan difference = BitişTarihi - BaşlangıçTarihi;
                    BaşlangıçTarihi = BaşlangıçTarihi.AddDays(-difference.Days);
                    BitişTarihi = BitişTarihi.AddDays(-difference.Days);
                    if (BaşlangıçTarihi < DateTime.MinValue)
                    {
                        BaşlangıçTarihi = DateTime.MinValue;
                    }
                    if (BitişTarihi < DateTime.MinValue)
                    {
                        BitişTarihi = DateTime.MinValue;
                    }
                    return;
                }
                BaşlangıçTarihi = BaşlangıçTarihi.AddDays(-1);
                BitişTarihi = BitişTarihi.AddDays(-1);
            },
            parameter => BaşlangıçTarihi > DateTime.MinValue && BitişTarihi > DateTime.MinValue);

        DateForward = new RelayCommand<object>(
            parameter =>
            {
                if (Keyboard.Modifiers == ModifierKeys.Alt)
                {
                    TimeSpan difference = BitişTarihi - BaşlangıçTarihi;
                    BaşlangıçTarihi = BaşlangıçTarihi.AddDays(difference.Days);
                    BitişTarihi = BitişTarihi.AddDays(difference.Days);
                    if (BitişTarihi > DateTime.Today)
                    {
                        BitişTarihi = DateTime.Today;
                    }
                    if (BaşlangıçTarihi > DateTime.Today)
                    {
                        BaşlangıçTarihi = DateTime.Today;
                    }
                    return;
                }
                BaşlangıçTarihi = BaşlangıçTarihi.AddDays(1);
                BitişTarihi = BitişTarihi.AddDays(1);
            },
            parameter => BitişTarihi < DateTime.Today && BaşlangıçTarihi < DateTime.Today);

        StartDateBack = new RelayCommand<object>(parameter => BaşlangıçTarihi = BaşlangıçTarihi.AddDays(-1), parameter => BaşlangıçTarihi > DateTime.MinValue);

        StartDateForward = new RelayCommand<object>(parameter => BaşlangıçTarihi = BaşlangıçTarihi.AddDays(1), parameter => BaşlangıçTarihi < BitişTarihi);

        EndDateBack = new RelayCommand<object>(parameter => BitişTarihi = BitişTarihi.AddDays(-1), parameter => BitişTarihi > BaşlangıçTarihi);

        EndDateForward = new RelayCommand<object>(parameter => BitişTarihi = BitişTarihi.AddDays(1), parameter => BitişTarihi < DateTime.Today);

        CycleSelectedDocuments = new RelayCommand<object>(
            async parameter =>
            {
                if (parameter is not ListBox listBox)
                {
                    return;
                }
                List<Scanner> listboxFiles = [.. MainWindow.cvs.View.OfType<Scanner>()];
                Scanner currentFile = listboxFiles.Where(z => z.Seçili).ElementAtOrDefault(cycleIndex);
                if (currentFile is null)
                {
                    return;
                }
                listBox.ScrollIntoView(currentFile);
                currentFile.BorderAnimation = true;
                cycleIndex = (cycleIndex + 1) % listboxFiles.Count(z => z.Seçili);
                await Task.Delay(1000);
                currentFile.BorderAnimation = false;
            },
            parameter => MainWindow.cvs?.View?.OfType<Scanner>().Count(z => z.Seçili) > 0);

        PrintImage = new RelayCommand<object>(parameter => PdfViewer.PdfViewer.PrintImageSource(parameter as ImageSource, 300, false), parameter => parameter is ImageSource);

        PlayAudio = new RelayCommand<object>(parameter => TwainCtrl.PlayNotificationSound(parameter as string), parameter => true);

        FocusControl = new RelayCommand<object>(
            parameter =>
            {
                if (parameter is UIElement uIElement)
                {
                    _ = uIElement.Focus();
                }
            },
            parameter => true);

        PlayAnimation = new RelayCommand<object>(
            parameter =>
            {
                Fold = 0.3;
                Mirror = 0;
                GenerateAnimationTimer();
            },
            parameter => true);

        StopFlagAnimation = new RelayCommand<object>(
            parameter =>
            {
                flaganimationtimer?.Stop();
                FlagProgress = 0;
            },
            parameter => true);

        AddToCalendar = new RelayCommand<object>(
            parameter =>
            {
                using (AppDbContext context = new())
                {
                    ReminderData reminderData = new() { Açıklama = CalendarDesc, Tarih = NotifyDate, FileName = (parameter as Scanner)?.FileName };
                    _ = context.ReminderData.Add(reminderData);
                    _ = context.SaveChanges();
                    ScannerData.Reminder.Add(reminderData);
                }
                CalendarDesc = null;
            },
            parameter => parameter is Scanner scanner && File.Exists(scanner?.FileName) && !string.IsNullOrWhiteSpace(CalendarDesc));

        ApplyCalendarData = new RelayCommand<object>(
            async parameter =>
            {
                using (AppDbContext context = new())
                {
                    context.Entry(SelectedReminder).State = EntityState.Modified;
                    _ = context.SaveChanges();
                }
                ScannerData.Reminder = await ReminderYükle();
                ScannerData.GörülenReminder = await GörülenReminderYükle();
            },
            parameter => SelectedReminder is not null);

        UndoApplyCalendarData = new RelayCommand<object>(
            parameter =>
            {
                SelectedReminder.Seen = false;
                if (ApplyCalendarData.CanExecute(SelectedReminder))
                {
                    ApplyCalendarData.Execute(SelectedReminder);
                }
            },
            parameter => SelectedReminder is not null && SelectedReminder.Tarih > DateTime.Today);

        LoadContributionData = new RelayCommand<object>(parameter => OnPropertyChanged(nameof(SelectedContributionYear)), parameter => true);

        AssociateExtension = new RelayCommand<object>(
            parameter =>
            {
                string[] association = (parameter as string)?.Split('|');
                bool altkeypressed = Keyboard.Modifiers == ModifierKeys.Alt;
                string message = altkeypressed ? $"{Translation.GetResStringValue("ASSOCIATE")} {Translation.GetResStringValue("DELETE")}" : $"{Translation.GetResStringValue("ASSOCIATE")}";
                if (MessageBox.Show(message, AppName, MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes)
                {
                    if (altkeypressed)
                    {
                        CreateFileAssociationCurrentUser(association[0], association[1], Process.GetCurrentProcess()?.MainModule?.FileName, $"{AppDomain.CurrentDomain.BaseDirectory}\\TwainControl.dll", association[2], true);
                    }
                    else
                    {
                        CreateFileAssociationCurrentUser(association[0], association[1], Process.GetCurrentProcess()?.MainModule?.FileName, $"{AppDomain.CurrentDomain.BaseDirectory}\\TwainControl.dll", association[2]);
                    }
                    NotifyShell();
                }
            },
            parameter => true);

        OpenSettings = new RelayCommand<object>(
            parameter =>
            {
                if (windowService.GetFirstWindow().DataContext is GpScannerViewModel gpScannerViewModel)
                {
                    SettingsWindowView settingsWindowView = windowService.GetFirstWindow<SettingsWindowView>();
                    if (settingsWindowView is not null)
                    {
                        _ = settingsWindowView.Activate();
                        return;
                    }
                    gpScannerViewModel.GenerateFlagAnimation();
                    SettingsWindowView settingswindow = new() { Owner = windowService.GetFirstWindow(), DataContext = gpScannerViewModel };
                    settingswindow.Closed += (s, e) => gpScannerViewModel.StopFlagAnimation.Execute(null);
                    _ = settingswindow.ShowDialog();
                }
            },
            parameter => Policy.CheckPolicy(nameof(OpenSettings)));

        ClearPdfCompressorBatchList = new RelayCommand<object>(
            parameter =>
            {
                if (parameter is ObservableCollection<BatchPdfData> list)
                {
                    list.Clear();
                }
            },
            parameter => parameter is ObservableCollection<BatchPdfData> list && list.Count > 0);

        LoadErrorEvents = new RelayCommand<object>(
            parameter =>
            {
                ErrorLogPath = $@"{ProfileFolder}\{ErrorFile}";
                if (File.Exists(ErrorLogPath))
                {
                    return;
                }

                OpenFileDialog openFileDialog = new() { Filter = "Log Dosyası (*.log)|*.log", Multiselect = false };
                if (openFileDialog.ShowDialog() != true)
                {
                    return;
                }

                ErrorLogPath = openFileDialog.FileName;
            },
            parameter => true);

        SaveZipErrorEvents = new RelayCommand<object>(
            async parameter =>
            {
                SaveFileDialog saveFileDialog = new() { Filter = "Zip Dosyası(*.zip)|*.zip", FileName = "Error.zip" };
                if (saveFileDialog.ShowDialog() == true)
                {
                    await SimpleArchiveViewer.ZipCompress([ErrorLogPath], saveFileDialog.FileName, null, null, true);
                }
            },
            parameter => File.Exists(ErrorLogPath));

        LoadGroupFilesMonth = new RelayCommand<object>(
            async parameter =>
            {
                List<ScannerFileDatas> files = await GetContributionFilesAsync();
                ObservableCollection<ContributionData> contributiondata = await GetContributionData(files, new DateTime(ContributionMonthYear, 1, 1), new DateTime(ContributionMonthYear, 12, 31));
                YearlyGroupData = contributiondata?.GroupBy(z => z.ContrubutionDate.Value.Month);
            },
            parameter => true);

        RunSqliteCommand = new RelayCommand<object>(
            async parameter =>
            {
                try
                {
                    using AppDbContext context = new();
                    if (context.Database.Exists())
                    {
                        if (IsSqlQuery)
                        {
                            SqlQueryData = await context.Database.SqlQuery<Data>(SqlText).ToListAsync();
                            return;
                        }
                        _ = context.Database.ExecuteSqlCommand(SqlText);
                        SqlText = "Select * From Data;";
                        SqlQueryData = await context.Database.SqlQuery<Data>(SqlText).ToListAsync();
                    }
                }
                catch (Exception ex)
                {
                    throw new ArgumentException(ex?.Message);
                }
            },
            parameter => File.Exists(Settings.Default.DatabaseFile) && !string.IsNullOrWhiteSpace(SqlText) && !sqlitedangerouscommands.Any(SqlText.ToLower().Contains));

        SelectValidFilesCommand = new RelayCommand<object>(
            async parameter =>
            {
                try
                {
                    using AppDbContext context = new();
                    if (!context.Database.Exists())
                    {
                        return;
                    }

                    List<Data> rawData = await context.Database.SqlQuery<Data>("Select * From Data;").ToListAsync();
                    List<string> zipdata = rawData.AsParallel().Where(z => File.Exists(z.FileName)).Select(z => z.FileName).ToList();
                    SaveFileDialog saveFileDialog = new() { Filter = "Zip Dosyası(*.zip)|*.zip", FileName = "Data.zip" };
                    if (saveFileDialog.ShowDialog() == true)
                    {
                        await SimpleArchiveViewer.ZipCompress(zipdata, saveFileDialog.FileName, new Progress<double>(progress => FileLoadProgress = progress), null, false);
                    }

                }
                catch (Exception ex)
                {
                    throw new ArgumentException(ex?.Message);
                }
            },
            parameter => File.Exists(Settings.Default.DatabaseFile));

        RunSqliteVacuumCommand = new RelayCommand<object>(
            async parameter =>
            {
                try
                {
                    using AppDbContext context = new();
                    if (context.Database.Exists())
                    {
                        _ = await context.Database.ExecuteSqlCommandAsync(TransactionalBehavior.DoNotEnsureTransaction, "VACUUM;");
                        _ = await context.SaveChangesAsync();
                        ExtendedMessageBox extendedMessageBox = new();
                        extendedMessageBox.ShowDialog(windowService.GetActiveWindow(), Translation.GetResStringValue("SUCCESS"), AppName);
                    }
                }
                catch (Exception ex)
                {
                    throw new ArgumentException(ex?.Message);
                }
            },
            parameter => File.Exists(Settings.Default.DatabaseFile));

        AddPdfGroupFilesMonthToControlPanel = new RelayCommand<object>(
            async parameter =>
            {
                if (parameter is object[] obj && obj[0] is string filepath && File.Exists(filepath) && obj[1] is TwainCtrl twainCtrl)
                {
                    await twainCtrl.AddFiles([filepath], twainCtrl.DecodeHeight);
                }
            },
            parameter => true);

        IgnoreUnindexedFileError = new RelayCommand<object>(
            async parameter =>
            {

                if (parameter is UnindexedData unIndexedData && File.Exists(unIndexedData.FileName))
                {
                    string ocrText = unIndexedData.FileName;
                    await SaveOcrTextToFileAsync(unIndexedData.FileName, ocrText);
                    _ = (UnIndexedFiles?.Remove(unIndexedData));
                }

            },
            parameter => true);

        MonthZipFile = new RelayCommand<object>(
            async parameter =>
            {
                if (parameter is not IGrouping<int, ContributionData> data)
                {
                    return;
                }
                string monthname = CultureInfo.CurrentCulture.DateTimeFormat.GetMonthName(data.Key);
                SaveFileDialog saveFileDialog = new() { Filter = "Zip Dosyası(*.zip)|*.zip", FileName = $"{monthname} {Translation.GetResStringValue("MERGE")}" };
                if (saveFileDialog.ShowDialog() == true)
                {
                    List<string> zippedfiles = [.. data.Where(z => z.Count > 0).SelectMany(z => ((ExtendedContributionData)z).Name)];
                    ScannerService.GetScanner().ProgressState = TaskbarItemProgressState.Normal;
                    await SimpleArchiveViewer.ZipCompress(zippedfiles, saveFileDialog.FileName, new Progress<double>(progress => ZipProgress = ScannerService.GetScanner().PdfSaveProgressValue = progress), zipfilecancellationToken);
                }
            },
            parameter => parameter is IGrouping<int, ContributionData> data && data.Count(z => z.Count > 0) > 0);

        SetDbBackUpFolder = new RelayCommand<object>(
            parameter =>
            {
                string path = FolderDialog.SelectFolder($"{Translation.GetResStringValue("AUTOFOLDER")}\n{Translation.GetResStringValue("BACKUPDB")}", null, Settings.Default.DataBaseBackUpFolder);
                if (!string.IsNullOrEmpty(path))
                {
                    DriveInfo driveInfo = new(path);
                    if (driveInfo.DriveType == DriveType.CDRom)
                    {
                        ExtendedMessageBox extendedMessageBox = new();
                        extendedMessageBox.ShowDialog(windowService.GetActiveWindow(), $"{Translation.GetResStringValue("ERROR")}\n{Translation.GetResStringValue("INVALIDFILENAME")}", AppName);
                        return;
                    }
                    Settings.Default.DataBaseBackUpFolder = path;
                }
            },
            parameter => true);

        SetDateToday = new RelayCommand<object>(parameter => BaşlangıçTarihi = BitişTarihi = DateTime.Today, parameter => BaşlangıçTarihi != DateTime.Today || BitişTarihi != DateTime.Today);

        ApplyCustomSize = new RelayCommand<object>(parameter => SelectedSize = new Size(Settings.Default.CustomWidth, Settings.Default.CustomHeight), parameter => true);

        CloseApp = new RelayCommand<object>(
            parameter =>
            {
                Window window = windowService.GetLastWindow();
                if (window?.GetFirstVisualChild<Grid>()?.Children?.OfType<ExtendedMessageBox>()?.Any() == true)
                {
                    return;
                }
                window?.Close();
            },
            parameter => true);

        AddEsclData = new RelayCommand<object>(
            async parameter =>
            {
                XDocument xDocument = await ESCLScanner.GetScannerCapabilitiesAsync($"{EsclUrl}:{EsclPort}");
                if (xDocument is not null)
                {
                    string scannerName = xDocument?.Root?.Element("ScannerCapabilities")?.Element("ScannerConfiguration")?.Element("Manufacturer")?.Value;
                    scannerName ??= xDocument?.Root?.Element("ScannerCapabilities")?.Element("ScannerConfiguration")?.Element("Model")?.Value;
                    string esclscanner = $"{scannerName}|{EsclUrl}:{EsclPort}";
                    if (!Twainsettings.Settings.Default.EsclScanners.Contains(esclscanner))
                    {
                        _ = Twainsettings.Settings.Default.EsclScanners.Add(esclscanner);
                        Twainsettings.Settings.Default.Save();
                        Twainsettings.Settings.Default.Reload();
                    }
                }
            },
            parameter => true);

        InstallPortablePackage = new RelayCommand<object>(
            parameter =>
            {
                OpenFileDialog openFileDialog = new() { FileName = "GpScannerPortable.zip", Filter = "Zip Package (*.zip)|*.zip", Multiselect = false };
                if (openFileDialog.ShowDialog() == true)
                {
                    string extractpath = $"{Path.GetDirectoryName(Process.GetCurrentProcess().MainModule.FileName)}";
                    TwainCtrl.ExtractAndHandleFiles(openFileDialog.FileName, extractpath);
                    Shutdown = true;
                }
            },
            parameter => IsAdministrator);

        RemoveEsclScanner = new RelayCommand<object>(
            parameter =>
            {
                Twainsettings.Settings.Default.EsclScanners.Remove(parameter as string);
                Twainsettings.Settings.Default.Save();
                Twainsettings.Settings.Default.Reload();
            },
            parameter => true);

        CheckStatusData = new RelayCommand<object>(
            async parameter =>
            {
                XDocument xDocument = await ESCLScanner.GetScannerStatusAsync($"{EsclUrl}:{EsclPort}");
                if (xDocument is not null)
                {
                    ExtendedMessageBox extendedMessageBox = new();
                    extendedMessageBox.ShowDialog(windowService.GetActiveWindow(), xDocument.ToString(), AppName);
                }
            },
            parameter => true);

        CheckCapabilitiesData = new RelayCommand<object>(
            async parameter =>
            {
                XDocument xDocument = await ESCLScanner.GetScannerCapabilitiesAsync($"{EsclUrl}:{EsclPort}");
                if (xDocument is not null)
                {
                    ExtendedMessageBox extendedMessageBox = new();
                    extendedMessageBox.ShowDialog(windowService.GetActiveWindow(), xDocument.ToString(), AppName);
                }
            },
            parameter => true);

        AppBringToFront = new RelayCommand<object>(
            parameter =>
            {
                windowService.GetFirstWindow()?.Show();
                windowService.GetFirstWindow().WindowState = WindowState.Maximized;
            },
            parameter => true);

        ResetThemeColor = new RelayCommand<object>(
            parameter =>
            {
                Twainsettings.Settings.Default.BorderColor = "Black";
                Twainsettings.Settings.Default.BorderBackground1 = "#FFFDFEFF";
                Twainsettings.Settings.Default.BorderBackground2 = "#FFC1D3EA";
                Twainsettings.Settings.Default.GroupBoxBackGround1 = "#FF48F3CA";
                Twainsettings.Settings.Default.GroupBoxBackGround2 = "#FE00B6E8";
                Twainsettings.Settings.Default.Save();
                Twainsettings.Settings.Default.Reload();
            },
            parameter => true);

        EditWithControlPanel = new RelayCommand<object>(
            parameter =>
            {
                if (windowService.GetActiveWindow() is MainWindow mainWindow && parameter is string filepath)
                {
                    if (string.Equals(Path.GetExtension(filepath), ".xps", StringComparison.InvariantCultureIgnoreCase))
                    {
                        mainWindow.twainCtrl.xpsViewer.XpsDataFilePath = filepath;
                        mainWindow.twainCtrl.SelectedTabIndex = 4;
                        return;
                    }
                    if (string.Equals(Path.GetExtension(filepath), ".docx", StringComparison.InvariantCultureIgnoreCase))
                    {
                        mainWindow.twainCtrl.docxViewer.DocxDataFilePath = filepath;
                        mainWindow.twainCtrl.SelectedTabIndex = 8;
                        return;
                    }
                    if (string.Equals(Path.GetExtension(filepath), ".eyp", StringComparison.InvariantCultureIgnoreCase))
                    {
                        mainWindow.twainCtrl.PdfImportViewer.PdfViewer.EypFilePath = filepath;
                        mainWindow.twainCtrl.SelectedTabIndex = 3;
                        return;
                    }
                    if (new string[] { ".zip", ".rar", ".7z", ".cbr", ".cbz", ".jb2zip" }.Any(z => string.Equals(z, Path.GetExtension(filepath), StringComparison.InvariantCultureIgnoreCase)))
                    {
                        mainWindow.twainCtrl.ArchiveVwr.ArchivePath = filepath;
                        mainWindow.twainCtrl.SelectedTabIndex = 2;
                        return;
                    }
                    if (drawcontrolimages.Any(z => string.Equals(z, Path.GetExtension(filepath), StringComparison.InvariantCultureIgnoreCase)))
                    {
                        BitmapImage bitmapImage = new(new Uri(filepath));
                        bitmapImage?.Freeze();
                        mainWindow.twainCtrl.drawControl.TemporaryImage = bitmapImage;
                        mainWindow.twainCtrl.SelectedTabIndex = 1;
                        return;
                    }
                    if (PdfViewer.PdfViewer.IsValidPdfFile(filepath))
                    {
                        mainWindow.twainCtrl.PdfImportViewer.PdfViewer.PdfFilePath = filepath;
                        mainWindow.twainCtrl.SelectedTabIndex = 3;
                    }
                }
            },
            parameter => true);
    }

    public RelayCommand<object> AddAdditionalIndexFolder { get; }

    public RelayCommand<object> AddEsclData { get; }

    public RelayCommand<object> AddPdfGroupFilesMonthToControlPanel { get; }

    public ICommand AddToCalendar { get; }

    public int AllPdfPage
    {
        get;

        set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged(nameof(AllPdfPage));
            }
        }
    } = 1;

    public RelayCommand<object> AppBringToFront { get; }

    public RelayCommand<object> ApplyCalendarData { get; }

    public RelayCommand<object> ApplyCustomSize { get; }

    public string AramaMetni
    {
        get;

        set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged(nameof(AramaMetni));
            }
        }
    }

    public ICommand AssociateExtension { get; }

    public IEnumerable<string> AudioFiles
    {
        get
        {
            string folder = $"{Environment.GetFolderPath(Environment.SpecialFolder.Windows)}\\Media";
            return Directory.Exists(folder) ? Directory.EnumerateFiles(folder, "*.wav", SearchOption.TopDirectoryOnly) : null;
        }
    }

    public ObservableCollection<string> BarcodeList
    {
        get;

        set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged(nameof(BarcodeList));
            }
        }
    } = [];

    public DateTime BaşlangıçTarihi
    {
        get;
        set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged(nameof(BaşlangıçTarihi));
            }
        }
    }

    public bool BatchDialogOpen
    {
        get;

        set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged(nameof(BatchDialogOpen));
            }
        }
    }

    public string BatchFolder
    {
        get;

        set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged(nameof(BatchFolder));
            }
        }
    }

    public int BatchFolderFileCount
    {
        get;
        set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged(nameof(BatchFolderFileCount));
            }
        }
    }

    public ObservableCollection<TessFiles> BatchFolderProcessedFileList
    {
        get;
        set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged(nameof(BatchFolderProcessedFileList));
            }
        }
    }

    public RelayCommand<object> BatchFolderTümünüİşaretiniKaldır { get; }

    public RelayCommand<object> BatchFolderTümünüİşaretle { get; }

    public RelayCommand<object> BatchFolderTümünüKaydet { get; }

    public RelayCommand<object> BatchFolderTümünüSil { get; }

    public RelayCommand<object> BatchMergeSelectedFiles { get; }

    public double BatchPdfSaveProgressValue
    {
        get;
        set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged(nameof(BatchPdfSaveProgressValue));
            }
        }
    }

    public BatchSupportedExtensions BatchSupportedExtensions { get; } = new();

    public ObservableCollection<BatchTxtOcr> BatchTxtOcrs
    {
        get;

        set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged(nameof(BatchTxtOcrs));
            }
        }
    }

    public DateTime BitişTarihi
    {
        get;
        set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged(nameof(BitişTarihi));
            }
        }
    }

    public ObservableCollection<string> BurnFiles
    {
        get;
        set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged(nameof(BurnFiles));
            }
        }
    } = [];

    public string CalendarDesc
    {
        get;
        set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged(nameof(CalendarDesc));
            }
        }
    }

    public XmlLanguage CalendarLang
    {
        get;

        set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged(nameof(CalendarLang));
            }
        }
    }

    public bool CalendarPanelIsExpanded
    {
        get;
        set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged(nameof(CalendarPanelIsExpanded));
            }
        }
    }

    public ICommand CancelBatchOcr { get; }

    public ICommand CancelOcr { get; }

    public RelayCommand<object> CancelUnindexedBatchOcr { get; }

    public RelayCommand<object> CancelZipFile { get; }

    public ICommand ChangeDataFolder { get; }

    public RelayCommand<object> CheckCapabilitiesData { get; }

    public int CheckedPdfCount
    {
        get;

        set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged(nameof(CheckedPdfCount));
            }
        }
    }

    public RelayCommand<object> CheckStatusData { get; }

    public ICommand CheckUpdate { get; }

    public RelayCommand<object> ClearPdfCompressorBatchList { get; }

    public RelayCommand<object> CloseApp { get; }

    public ObservableCollection<BatchPdfData> CompressedFiles
    {
        get;

        set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged(nameof(CompressedFiles));
            }
        }
    } = [];

    public List<Size> CompressorList { get; } = new List<Size>() { { new Size(72, 80) }, { new Size(96, 75) }, { new Size(120, 70) }, { new Size(150, 65) }, { new Size(200, 60) }, };

    public ObservableCollection<ContributionData> ContributionData
    {
        get;
        set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged(nameof(ContributionData));
            }
        }
    }

    public int ContributionDocumentCount
    {
        get;

        set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged(nameof(ContributionDocumentCount));
            }
        }
    }

    public int ContributionMonthYear
    {
        get;
        set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged(nameof(ContributionMonthYear));
            }
        }
    } = DateTime.Now.Year;

    public double ContributionPreviewSize
    {
        get;
        set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged(nameof(ContributionPreviewSize));
            }
        }
    } = 160;

    public ICommand CycleSelectedDocuments { get; }

    public ICommand DateBack { get; }

    public ICommand DateForward { get; }

    public bool DetectBarCode
    {
        get;

        set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged(nameof(DetectBarCode));
            }
        }
    } = true;

    public bool DocumentPanelIsExpanded
    {
        get;

        set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged(nameof(DocumentPanelIsExpanded));
            }
        }
    }

    public ObservableCollection<Scanner> Dosyalar
    {
        get;

        set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged(nameof(Dosyalar));
            }
        }
    }

    public RelayCommand<object> EditWithControlPanel { get; }

    public RelayCommand<object> EndDateBack { get; }

    public RelayCommand<object> EndDateForward { get; }

    public string Error => string.Empty;

    public string ErrorLogPath
    {
        get;
        set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged(nameof(ErrorLogPath));
            }
        }
    }

    public string EsclPort
    {
        get;
        set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged(nameof(EsclPort));
            }
        }
    }

    public string EsclUrl
    {
        get;
        set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged(nameof(EsclUrl));
            }
        }
    }

    public ICommand ExploreFile { get; }

    public double FileLoadProgress
    {
        get;

        set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged(nameof(FileLoadProgress));
            }
        }
    }

    public ObservableCollection<Chart> FilesChartList
    {
        get;
        set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged(nameof(FilesChartList));
            }
        }
    }

    public ObservableCollection<string> FileSystemWatcherProcessedFileList
    {
        get;
        set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged(nameof(FileSystemWatcherProcessedFileList));
            }
        }
    }

    public ObservableCollection<CheckBoxItem> FilterTypes { get; set; } = [];

    public int FlagProgress
    {
        get;
        set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged(nameof(FlagProgress));
            }
        }
    }

    public RelayCommand<object> FocusControl { get; }

    public double Fold
    {
        get;

        set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged(nameof(Fold));
            }
        }
    } = 0.3;

    public RelayCommand<object> GridSplitterMouseDoubleClick { get; }

    public RelayCommand<object> GridSplitterMouseRightButtonDown { get; }

    public ObservableCollection<string> HistoryList
    {
        get;
        set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged(nameof(HistoryList));
            }
        }
    } = [.. Settings.Default?.FileSearchHistory?.OfType<string>()];

    public ObservableCollection<string> HistorySaveList { get; set; } = [];

    public RelayCommand<object> IgnoreUnindexedFileError { get; }

    public int IndexedFileCount
    {
        get;

        set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged(nameof(IndexedFileCount));
            }
        }
    }

    public RelayCommand<object> InstallPortablePackage { get; }

    public bool IsAdministrator
    {
        get
        {
            using WindowsIdentity identity = WindowsIdentity.GetCurrent();
            WindowsPrincipal principal = new(identity);
            field = principal.IsInRole(WindowsBuiltInRole.Administrator);
            return field;
        }
    }

    public bool IsSqlQuery
    {
        get;
        set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged(nameof(IsSqlQuery));
            }
        }
    } = true;

    public FlowDirection LangFlowDirection
    {
        get;
        set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged(nameof(LangFlowDirection));
            }
        }
    } = FlowDirection.LeftToRight;

    public bool ListBoxBorderAnimation
    {
        get;

        set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged(nameof(ListBoxBorderAnimation));
            }
        }
    }

    public PropertyInfo[] ListBoxColors { get; } = typeof(Colors).GetProperties();

    public RelayCommand<object> LoadContributionData { get; }

    public RelayCommand<object> LoadErrorEvents { get; }

    public RelayCommand<object> LoadFiles { get; }

    public RelayCommand<object> LoadGroupFilesMonth { get; }

    public RelayCommand<object> LoadRemainder { get; }

    public RelayCommand<object> LoadUnindexedFiles { get; }

    public GridLength MainWindowDocumentGuiControlLength
    {
        get => mainWindowDocumentGuiControlLength;

        set
        {
            if (mainWindowDocumentGuiControlLength != value)
            {
                mainWindowDocumentGuiControlLength = value;
                OnPropertyChanged(nameof(MainWindowDocumentGuiControlLength));
            }
        }
    }

    public GridLength MainWindowGuiControlLength
    {
        get => mainWindowGuiControlLength;

        set
        {
            if (mainWindowGuiControlLength != value)
            {
                mainWindowGuiControlLength = value;
                OnPropertyChanged(nameof(MainWindowGuiControlLength));
            }
        }
    }

    public double Mirror
    {
        get;
        set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged(nameof(Mirror));
            }
        }
    }

    public ICommand ModifyGridWidth { get; }

    public RelayCommand<object> MonthZipFile { get; }

    public bool NetFxVersionSupported
    {
        get
        {
            using RegistryKey ndpKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry32).OpenSubKey(@"SOFTWARE\Microsoft\NET Framework Setup\NDP\v4\Full");
            return (int?)(ndpKey?.GetValue("Release")) > NetFxMinVersion;
        }
    }

    public DateTime NotifyDate
    {
        get;
        set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged(nameof(NotifyDate));
            }
        }
    } = DateTime.Today;

    public bool OcrAllPdfPages
    {
        get;
        set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged(nameof(OcrAllPdfPages));
            }
        }
    }

    public double OcrAllPdfPagesProgress
    {
        get;
        set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged(nameof(OcrAllPdfPagesProgress));
            }
        }
    }

    public bool OcrIsBusy
    {
        get;

        set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged(nameof(OcrIsBusy));
            }
        }
    }

    public ICommand OcrPage { get; }

    public double OcrPageCount
    {
        get;

        set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged(nameof(OcrPageCount));
            }
        }
    }

    public ICommand OcrPdfThumbnailPage { get; }

    public ICommand OpenOriginalFile { get; }

    public RelayCommand<object> OpenSettings { get; }

    public string PatchFileName
    {
        get;

        set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged(nameof(PatchFileName));
            }
        }
    }

    public string PatchProfileName
    {
        get => field?.Split('|')[0];

        set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged(nameof(PatchProfileName));
            }
        }
    }

    public string PatchTag
    {
        get;

        set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged(nameof(PatchTag));
            }
        }
    }

    public PdfViewer.FitImageOrientation PdfAllPageOrientation
    {
        get;
        set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged(nameof(PdfAllPageOrientation));
            }
        }
    } = PdfViewer.FitImageOrientation.Width;

    public ICommand PdfBirleştir { get; }

    public bool PdfCompressorItemToggle
    {
        get;
        set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged(nameof(PdfCompressorItemToggle));
            }
        }
    }

    public double PdfMergeProgressValue
    {
        get;

        set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged(nameof(PdfMergeProgressValue));
            }
        }
    }

    public RelayCommand<object> PdfZipBirleştir { get; }

    public RelayCommand<object> PlayAnimation { get; }

    public RelayCommand<object> PlayAudio { get; }

    public ICommand PrintImage { get; }

    public Brush ProgressBarForegroundBrush
    {
        get;

        set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged(nameof(ProgressBarForegroundBrush));
            }
        }
    } = Brushes.Green;

    public ObservableCollection<string> RecentFiles { get; set; } = [];

    public ICommand RegisterSti { get; }

    public RelayCommand<object> RemoveAdditionalIndexFolder { get; }

    public RelayCommand<object> RemoveEsclScanner { get; }

    public ICommand RemovePatchProfile { get; }

    public RelayCommand<object> RemoveSearchHistory { get; }

    public ICommand ResetSettings { get; }

    public RelayCommand<object> ResetThemeColor { get; }

    public double Ripple
    {
        get;
        set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged(nameof(Ripple));
            }
        }
    }

    public RelayCommand<object> RunSqliteCommand { get; }

    public RelayCommand<object> RunSqliteVacuumCommand { get; }

    public List<string[]> SampleSqlQueryLists { get; } = [["1", "Select * From Data;"], ["2", "Select * From Data Where FileContent='';"], ["3", "Select * From Data Where QrData='';"],];

    public ICommand SavePatchProfile { get; }

    public ICommand SaveQrImage { get; }

    public RelayCommand<object> SaveZipErrorEvents { get; }

    public ObservableCollection<OcrData> ScannedText
    {
        get;

        set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged(nameof(ScannedText));
            }
        }
    } = [];

    public ScannerData ScannerData { get; set; }

    public IScannerService ScannerService { get; }

    public RelayCommand<object> SearchDocument { get; }

    public bool SearchDocumentFilterDialogIsOpen
    {
        get;
        set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged(nameof(SearchDocumentFilterDialogIsOpen));
            }
        }
    }

    public bool SearchProgressIndeterminate
    {
        get;
        set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged(nameof(SearchProgressIndeterminate));
            }
        }
    }

    public string SeçiliDil
    {
        get;

        set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged(nameof(SeçiliDil));
            }
        }
    }

    public TessFiles SelectedBatchFile
    {
        get;
        set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged(nameof(SelectedBatchFile));
            }
        }
    }

    public Size SelectedCompressorProfile
    {
        get => selectedCompressorProfile;
        set
        {
            if (selectedCompressorProfile != value)
            {
                selectedCompressorProfile = value;
                OnPropertyChanged(nameof(SelectedCompressorProfile));
            }
        }
    }

    public ContributionData SelectedContribution
    {
        get;
        set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged(nameof(SelectedContribution));
            }
        }
    }

    public int SelectedContributionYear
    {
        get;
        set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged(nameof(SelectedContributionYear));
            }
        }
    } = DateTime.Now.Year;

    public ReminderData SelectedReminder
    {
        get;
        set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged(nameof(SelectedReminder));
            }
        }
    }

    public Size SelectedSize
    {
        get => selectedSize;

        set
        {
            if (selectedSize != value)
            {
                selectedSize = value;
                OnPropertyChanged(nameof(SelectedSize));
            }
        }
    }

    public RelayCommand<object> SelectValidFilesCommand { get; }

    public ICommand SetBatchFolder { get; }

    public RelayCommand<object> SetBatchSaveFolder { get; }

    public ICommand SetBatchWatchFolder { get; }

    public RelayCommand<object> SetDateToday { get; }

    public RelayCommand<object> SetDbBackUpFolder { get; }

    public int[] SettingsPagePdfDpiList { get; } = PdfViewer.PdfViewer.DpiList;

    public int[] SettingsPagePictureResizeList { get; } = [.. Enumerable.Range(5, 100).Where(z => z % 5 == 0)];

    public bool ShowUnindexedFileWarn
    {
        get;

        set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged(nameof(ShowUnindexedFileWarn));
            }
        }
    }

    public bool Shutdown
    {
        get;

        set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged(nameof(Shutdown));
            }
        }
    }

    public List<Data> SqlQueryData
    {
        get;

        set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged(nameof(SqlQueryData));
            }
        }
    }

    public string SqlText
    {
        get;

        set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged(nameof(SqlText));
            }
        }
    } = string.Empty;

    public RelayCommand<object> StartDateBack { get; }

    public RelayCommand<object> StartDateForward { get; }

    public ICommand StartPdfBatch { get; }

    public ICommand StartTxtBatch { get; }

    public RelayCommand<object> StopFlagAnimation { get; }

    public SupportedExtensions SupportedExtensions { get; } = new();

    public ICommand Tersiniİşaretle { get; }

    public bool TesseractAnyLanguageSelected => TesseractViewModel?.TesseractFiles?.Count(z => z.Checked) > 0;

    public bool TesseractOrientationLanguageAvailable => TesseractViewModel?.TesseractFiles?.Any(z => z.Name == "osd") == true;
    public bool WingDings2FontAvailable => FontExists("Wingdings 2");
    public bool WingDings3FontAvailable => FontExists("Wingdings 3");

    public TesseractViewModel TesseractViewModel
    {
        get;

        set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged(nameof(TesseractViewModel));
            }
        }
    }

    private bool FontExists(string fontName)
    {
        using InstalledFontCollection fonts = new();

        return fonts.Families.Any(f =>
            string.Equals(f.Name, fontName, StringComparison.OrdinalIgnoreCase));
    }

    public bool TesseractVisualCRuntimeInstalled => CheckFileVersion($@"{Environment.SystemDirectory}\msvcp140.dll") > new Version(MinimumVcVersion);

    public long TotalFileSize
    {
        get;
        set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged(nameof(TotalFileSize));
            }
        }
    }

    public TranslateViewModel TranslateViewModel
    {
        get;

        set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged(nameof(TranslateViewModel));
            }
        }
    }

    public ICommand Tümünüİşaretle { get; }

    public ICommand TümününİşaretiniKaldır { get; }

    public TwainCtrl TwainCtrl { get; }

    public RelayCommand<object> UndoApplyCalendarData { get; }

    public ObservableCollection<UnindexedData> UnIndexedFiles
    {
        get;
        set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged(nameof(UnIndexedFiles));
            }
        }
    }

    public int UnIndexedPdfOcrDpi
    {
        get;
        set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged(nameof(UnIndexedPdfOcrDpi));
            }
        }
    } = 72;

    public RelayCommand<object> UnindexedAllFilesOcr { get; }

    public RelayCommand<object> UnindexedFileOcr { get; }

    public ICommand UnRegisterSti { get; }

    public RelayCommand<object> UploadSharePoint { get; }

    public bool UseLzma
    {
        get;
        set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged(nameof(UseLzma));
            }
        }
    }

    public IWindowService WindowService { get; }

    public RelayCommand<object> WordOcrPdfThumbnailPage { get; }

    public IEnumerable<IGrouping<int, ContributionData>> YearlyGroupData
    {
        get;
        set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged(nameof(YearlyGroupData));
            }
        }
    }

    public IEnumerable<int> Years { get; } = Enumerable.Range(DateTime.Now.Year - 10, 11);

    public double ZipProgress
    {
        get;
        set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged(nameof(ZipProgress));
            }
        }
    }

    public string this[string columnName] => columnName switch
    {
        "IsAdministrator" when !IsAdministrator => "FOLDERACCESS",
        "SqlText" when !string.IsNullOrWhiteSpace(SqlText) && sqlitedangerouscommands.Any(z => SqlText.Contains(z, StringComparison.OrdinalIgnoreCase)) => "ERROR",
        _ => null
    };

    public static void BackupDatabaseFile()
    {
        if (!File.Exists(Settings.Default.DatabaseFile))
        {
            return;
        }
        string databaseFilePath = Settings.Default.DatabaseFile;
        FileInfo fi = new(databaseFilePath);
        string backupFileName = $"{fi.DirectoryName}\\{DateTime.Today.DayOfWeek}.db";
        string backupFolderPath = Settings.Default.DataBaseBackUpFolder;
        if (Directory.Exists(backupFolderPath))
        {
            backupFileName = $"{backupFolderPath}\\{DateTime.Today.DayOfWeek}.db";
        }
        else
        {
            Settings.Default.DataBaseBackUpFolder = string.Empty;
        }
        File.Copy(databaseFilePath, backupFileName, true);
    }

    public static async Task WriteToLogFile(string filePath, string content)
    {
        using StreamWriter writer = new(filePath, true);
        await writer?.WriteLineAsync($"{DateTime.Now} {content}");
    }

    public void AddBarcodeToList(string barcodecontent)
    {
        if (!string.IsNullOrWhiteSpace(barcodecontent))
        {
            BarcodeList?.Add(barcodecontent);
        }
    }

    public string GetFileNameFromPatchCodeResult(string qrcodetag)
    {
        if (string.IsNullOrWhiteSpace(qrcodetag))
        {
            return Translation.GetResStringValue("DEFAULTSCANNAME");
        }

        List<string> patchcodes = [.. Settings.Default.PatchCodes.Cast<string>()];
        string matchingPatchCode = patchcodes?.Find(z => z.Split('|')[0] == qrcodetag);
        return matchingPatchCode?.Split('|')[1] ?? Translation.GetResStringValue("DEFAULTSCANNAME");
    }

    public async Task<ObservableCollection<Scanner>> GetScannerFileData()
    {
        if (!Directory.Exists(Twainsettings.Settings.Default.AutoFolder))
        {
            return [];
        }

        ObservableCollection<Scanner> list = [];
        ConcurrentBag<Scanner> templist = [];
        try
        {
            List<string> allfilepaths = [.. Settings.Default.AdditionalIndexFolders.OfType<string>(), Twainsettings.Settings.Default.AutoFolder,];
            IProgress<double> progress = new Progress<double>(p => FileLoadProgress = p);
            return await Task.Run(
                () =>
                {
                    List<string> files = GetAllFilesFromPaths(allfilepaths, file => SupportedExtensions.FileCategories.SelectMany(z => z.Extensions).Select(z => z.Name).Contains(Path.GetExtension(file).ToLowerInvariant()));

                    int totalFiles = files.Count;
                    int processed = 0;

                    ParallelOptions opts = new() { MaxDegreeOfParallelism = Environment.ProcessorCount };

                    _ = Parallel.ForEach(
                        files,
                        opts,
                        dosya =>
                        {
                            FileInfo fi = new(dosya);
                            if ((fi.Attributes & (FileAttributes.Hidden | FileAttributes.System)) == 0)
                            {
                                templist.Add(new Scanner { FileName = dosya, FolderName = fi.Directory?.Name, FileSize = fi.Length / 1048576F });
                            }

                            int current = Interlocked.Increment(ref processed);
                            if (current % 100 == 0 || current == totalFiles)
                            {
                                progress.Report(current / (double)totalFiles);
                            }
                        });

                    List<Scanner> sorted = [.. templist];
                    sorted.Sort(new ScannerStrCmpLogicalComparer());

                    return new ObservableCollection<Scanner>(sorted);
                });
        }
        catch (UnauthorizedAccessException)
        {
            return list;
        }
    }

    public bool NeedAppUpdate()
    {
        return Settings.Default.CheckAppUpdate && DateTime.Now > Settings.Default.LastCheckDate.AddDays(Settings.Default.UpdateInterval);
    }

    public void RefreshItems<T>(ObservableCollection<T> collection, Func<T, bool> predicate, Action<T> refreshAction)
    {
        foreach (T item in collection.Where(predicate).ToList())
        {
            refreshAction(item);
        }
    }

    public void RegisterBatchImageFileWatcher(Paper paper, string batchfolder, string batchsavefolder)
    {
        if (!Directory.Exists(batchfolder) || !Directory.Exists(batchsavefolder) || paper is null)
        {
            return;
        }
        FileSystemWatcherProcessedFileList = [];
        IProgress<double> progress = new Progress<double>(value => BatchPdfSaveProgressValue = value);
        FileSystemWatcher watcher = new(batchfolder) { NotifyFilter = NotifyFilters.FileName, Filter = "*.*", IncludeSubdirectories = true, EnableRaisingEvents = true };
        watcher.Created += async (s, e) =>
                           {
                               string currentfilepath = e.FullPath;
                               string currentfilename = e.Name;
                               int filecount = FastFileSearch.EnumerateFilepaths(batchfolder).Count(file => BatchSupportedExtensions?.BatchImageFileExtensions.Any(z => z.Checked && z.Name == Path.GetExtension(file).ToLowerInvariant()) == true);
                               bool isFileLocked = IsFileLocked(currentfilepath);
                               while (isFileLocked)
                               {
                                   await Task.Delay(100);
                                   isFileLocked = IsFileLocked(currentfilepath);
                               }

                               try
                               {
                                   if (File.Exists(currentfilepath) && BatchSupportedExtensions?.BatchImageFileExtensions.Any(z => z.Checked && z.Name == Path.GetExtension(currentfilename).ToLowerInvariant()) == true)
                                   {
                                       await FileSystemWatcherOcrFile(paper, batchsavefolder, currentfilepath, currentfilename);
                                       await Application.Current?.Dispatcher?.InvokeAsync(
                                       () =>
                                       {
                                           string item = $"{batchsavefolder}\\{Path.ChangeExtension(currentfilename, ".pdf")}";
                                           FileSystemWatcherProcessedFileList?.Add(item);
                                           progress.Report((double)FileSystemWatcherProcessedFileList.Count / filecount);
                                       });
                                   }
                               }
                               catch (Exception ex)
                               {
                                   await WriteToLogFile($@"{ProfileFolder}\{ErrorFile}", ex?.Message);
                               }
                           };
    }

    public void ReloadDocumentViewerFiles()
    {
        if (WindowService?.GetActiveWindow()?.DataContext is DocumentViewerModel documentViewerModel)
        {
            string currentfile = documentViewerModel.FilePath;
            CollectionViewSource.GetDefaultView(documentViewerModel.DirectoryAllPdfFiles)?.Refresh();
            documentViewerModel.FilePath = null;
            documentViewerModel.FilePath = currentfile;
        }
    }

    internal void NotifyBaşlangıçTarihi()
    {
        OnPropertyChanged(nameof(BaşlangıçTarihi));
    }

    private void AddToSearchListoryList(int historyCount = 15)
    {
        if (string.IsNullOrWhiteSpace(AramaMetni) || (HistoryList?.Contains(AramaMetni)) == true)
        {
            return;
        }
        StringCollection fileSearchHistory = Settings.Default?.FileSearchHistory;
        if (fileSearchHistory == null)
        {
            return;
        }
        if (fileSearchHistory.Count >= historyCount)
        {
            fileSearchHistory.RemoveAt(fileSearchHistory.Count - 1);
        }
        fileSearchHistory.Insert(0, AramaMetni);
        Settings.Default.Save();
        HistoryList = [.. Settings.Default.FileSearchHistory.OfType<string>()];
    }

    private void AnimationOnTick(object sender, EventArgs e)
    {
        if (StillImageHelper.FirstLanuchScan)
        {
            StopAnimation();
            return;
        }

        switch (Settings.Default.AnimationType)
        {
            case 0:
                Fold -= 0.01;
                if (Fold <= 0)
                {
                    StopAnimation();
                }
                break;
            case 1:
                Ripple++;
                if (Ripple > 100)
                {
                    StopAnimation();
                }
                break;
            case 2:
                Mirror += 0.01;
                if (Mirror > 1)
                {
                    StopAnimation();
                }
                break;
        }

        void StopAnimation()
        {
            Fold = 0;
            Ripple = 0;
            Mirror = 1;
            timer.Stop();
            timer.Tick -= AnimationOnTick;
        }
    }

    private StringBuilder AppendPdfText(PdfiumViewer.PdfDocument document)
    {
        StringBuilder builder = new();
        for (int i = 0; i < document.PageCount; i++)
        {
            _ = builder.AppendLine(document.GetPdfText(i));
        }
        return builder;
    }

    private FlowDirection ChangeApplicationFlowDirection(string lang)
    {
        LangFlowDirection = FlowDirection.LeftToRight;
        LangFlowDirection = lang switch
        {
            "عربي" or "فلسطين" or "لبنان" or "ایرانی" => FlowDirection.RightToLeft,
            _ => FlowDirection.LeftToRight
        };
        return LangFlowDirection;
    }

    private Version CheckFileVersion(string filepath)
    {
        return File.Exists(filepath) ? new Version(FileVersionInfo.GetVersionInfo(filepath).FileVersion) : null;
    }

    private async void CreateEmptySqliteDatabaseAsync()
    {
        try
        {
            string targetPath = Path.Combine(ProfileFolder, "Data.db");
            if (File.Exists(targetPath))
            {
                return;
            }
            _ = Directory.CreateDirectory(ProfileFolder);
            string sourcePath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Data.db");

            if (File.Exists(sourcePath))
            {
                File.Copy(sourcePath, targetPath);
            }
            else
            {
                const string url = "https://github.com/goksenpasli/GpScanner/raw/refs/heads/GpScanner-5.0/GpScanner/data.db";
                string tempPath = $"{targetPath}.download";
                using HttpClient client = new();
                using HttpResponseMessage response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
                _ = response.EnsureSuccessStatusCode();
                using Stream input = await response.Content.ReadAsStreamAsync();
                using (FileStream output = File.Create(tempPath))
                {
                    await input.CopyToAsync(output);
                }
                File.Move(tempPath, targetPath);
            }

            Settings.Default.DatabaseFile = targetPath;
            Settings.Default.Save();
        }
        catch (Exception ex)
        {
            _ = MessageBox.Show($"Error occurred while creating SQLite database:\n\n{ex.Message}", "Database Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void CreateFileAssociationCurrentUser(string extension, string fileTypeDescription, string exepath, string iconPath, string iconindex = "0", bool delete = false)
    {
        string extensionKeyPath = $@"Software\Classes\{extension}";
        string fileTypeKeyPath = $@"Software\Classes\{fileTypeDescription}";

        if (delete)
        {
            using RegistryKey classesKey = Registry.CurrentUser.OpenSubKey("Software\\Classes", true);
            if (classesKey is not null)
            {
                classesKey.DeleteSubKeyTree(extension, throwOnMissingSubKey: false);
                classesKey.DeleteSubKeyTree(fileTypeDescription, throwOnMissingSubKey: false);
            }
        }
        else
        {
            using RegistryKey extensionKey = Registry.CurrentUser.CreateSubKey(extensionKeyPath);
            extensionKey?.SetValue(string.Empty, fileTypeDescription);
            using RegistryKey fileTypeKey = Registry.CurrentUser.CreateSubKey(fileTypeKeyPath);
            using RegistryKey iconKey = fileTypeKey?.CreateSubKey("DefaultIcon");
            iconKey?.SetValue(string.Empty, $"{iconPath},{iconindex}");
            using RegistryKey commandKey = fileTypeKey?.CreateSubKey(@"shell\open\command");
            commandKey?.SetValue(string.Empty, $@"""{exepath}"" ""%1""");
        }
    }

    private void Default_PropertyChanged(object sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is "RegisterBatchWatcher" && Settings.Default.RegisterBatchWatcher && WindowService.GetActiveWindow() is MainWindow mainWindow)
        {
            RegisterBatchImageFileWatcher(mainWindow.twainCtrl.SelectedPaper, Settings.Default.BatchFolder, Settings.Default.BatchSaveFolder);
        }

        if (e.PropertyName is "BatchFolder" or "BatchSaveFolder")
        {
            if (!Directory.Exists(Settings.Default.BatchFolder) || !Directory.Exists(Settings.Default.BatchSaveFolder))
            {
                Settings.Default.RegisterBatchWatcher = false;
            }
        }

        if (e.PropertyName is "StartWithWindows")
        {
            RunAtStartup(Settings.Default.StartWithWindows);
            if (Settings.Default.StartWithWindows)
            {
                Settings.Default.MinimizeTray = true;
                Settings.Default.ShowTrayIcon = true;
            }
        }

        if (e.PropertyName is "ApplyIdleIndexOcr")
        {
            RunIdleIndexOperation();
        }

        if (!string.IsNullOrEmpty(Settings.Default.BatchFolder) && !Directory.Exists(Settings.Default.BatchFolder))
        {
            Settings.Default.BatchFolder = string.Empty;
            Settings.Default.RegisterBatchWatcher = false;
        }

        if (!string.IsNullOrEmpty(Settings.Default.BatchSaveFolder) && !Directory.Exists(Settings.Default.BatchSaveFolder))
        {
            Settings.Default.BatchSaveFolder = string.Empty;
            Settings.Default.RegisterBatchWatcher = false;
        }

        Settings.Default.Save();
    }

    private void DrawFileSizeGraph(bool showfilegraph = false)
    {
        if (!showfilegraph || MainWindow.cvs?.View is not ICollectionView collection)
        {
            return;
        }
        FilesChartList = [];
        foreach (Scanner file in collection)
        {
            FilesChartList.Add(new Chart() { ChartBrush = Brushes.Blue, ChartValue = Math.Round(file.FileSize, 2), Description = Path.GetFileName(file.FileName) });
        }
    }

    private bool ExistsInArchive(string filename, bool apply = false, long filesize = 5_242_880)
    {
        if (apply)
        {
            try
            {
                FileInfo fi = new(filename);
                if (SupportedExtensions.FileCategories?.SelectMany(z => z.Extensions).Where(item => item.SearchInArchive)?.Select(item => item.Name).Contains(Path.GetExtension(filename).ToLowerInvariant()) == true && fi.Length > 0 && fi.Length <= filesize)
                {
                    using ArchiveFile archive = new(filename);
                    return archive?.Entries?.Any(z => z.FileName.IndexOf(AramaMetni, StringComparison.CurrentCultureIgnoreCase) >= 0) == true;
                }
            }
            catch (Exception)
            {
                return false;
            }
        }
        return false;
    }

    private async Task FileSystemWatcherOcrFile(Paper paper, string batchsavefolder, string currentfilepath, string currentfilename)
    {
        try
        {
            ObservableCollection<OcrData> scannedText = null;
            ILoadFileHandler webpHandler = new WebpFileHandler();
            ILoadFileHandler imageHandler = new ImageFileHandler();
            ILoadFileHandler jb2Handler = new Jb2FileHandler();
            byte[] imageBytes = null;

            if (webpHandler.IsValidFile(currentfilename))
            {
                imageBytes = (await webpHandler.LoadWebpImage(96, currentfilepath, true)).ToTiffJpegByteArray(Format.Jpg);
            }
            else if (imageHandler.IsValidFile(currentfilename))
            {
                scannedText = await currentfilepath.OcrAsync(Settings.Default.DefaultTtsLang);
            }
            else if (jb2Handler.IsValidFile(currentfilename))
            {
                imageBytes = (await jb2Handler.LoadImageAsync(currentfilepath)).ToTiffJpegByteArray(Format.Jpg);
            }
            if (imageBytes is not null)
            {
                scannedText = await imageBytes.OcrAsync(Settings.Default.DefaultTtsLang);
                imageBytes = null;
            }
            string pdfFileName = Path.ChangeExtension(currentfilename, ".pdf");
            string pdfFilePath = Path.Combine(batchsavefolder, pdfFileName);
            await Task.Run(
                () =>
                {
                    using PdfDocument pdfdocument = Settings.Default.PdfBatchCompress
                                                    ? BitmapFrame.Create(new Uri(currentfilepath)).GeneratePdf(scannedText, Format.Jpg, paper, Twainsettings.Settings.Default.JpegQuality, Twainsettings.Settings.Default.ImgLoadResolution)
                                                    : currentfilepath.GeneratePdf(paper, scannedText);
                    pdfdocument.Save(pdfFilePath);
                });

        }
        catch (Exception ex)
        {
            await WriteToLogFile($@"{ProfileFolder}\{ErrorFile}", ex?.Message);
        }
    }

    private bool FilterDate(object x)
    {
        Scanner scanner = (Scanner)x;
        return DateTime.TryParseExact(Directory.GetParent(scanner?.FileName).Name, Twainsettings.Settings.Default.FolderDateFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime result) &&
        BaşlangıçTarihi <= BitişTarihi &&
        BaşlangıçTarihi <= DateTime.Today &&
        BitişTarihi <= DateTime.Today &&
        result >= BaşlangıçTarihi &&
        result <= BitişTarihi;
    }

    private void GenerateAnimationTimer()
    {
        timer = new DispatcherTimer(DispatcherPriority.Normal) { Interval = TimeSpan.FromMilliseconds(15) };
        timer.Tick += AnimationOnTick;
        timer.Start();
    }

    private void GenerateFlagAnimation()
    {
        if (DesignerProperties.GetIsInDesignMode(new DependencyObject()))
        {
            return;
        }
        int direction = 1;
        flaganimationtimer = new(DispatcherPriority.SystemIdle) { Interval = TimeSpan.FromMilliseconds(25) };
        flaganimationtimer.Tick += (sender, e) =>
                                   {
                                       if (FlagProgress >= 85)
                                       {
                                           direction = -1;
                                       }
                                       if (FlagProgress <= 15)
                                       {
                                           direction = 1;
                                       }
                                       FlagProgress += direction;
                                   };
        flaganimationtimer.Start();
    }

    private void GenerateJumpList()
    {
        if (!IsWin7OrAbove())
        {
            return;
        }
        string fileName = Process.GetCurrentProcess().MainModule.FileName;
        FileVersionInfo version = FileVersionInfo.GetVersionInfo(fileName);
        JumpTask update = new()
        {
            IconResourcePath = $@"{AppDomain.CurrentDomain.BaseDirectory}\twux32.exe",
            Description = $"GPSCANNER {Translation.GetResStringValue("UPDATE")}",
            ApplicationPath = $@"{AppDomain.CurrentDomain.BaseDirectory}\twux32.exe",
            Arguments = $"https://github.com/goksenpasli/GpScanner/releases/download/{version.FileMajorPart}.{version.FileMinorPart}/GpScanner-Setup.txt",
            Title = Translation.GetResStringValue("UPDATE")
        };
        JumpTask scan = new() { Arguments = "/StiDevice:", Description = Translation.GetResStringValue("SCAN"), ApplicationPath = fileName, Title = Translation.GetResStringValue("SCAN") };
        JumpList list = JumpList.GetJumpList(Application.Current);
        list ??= new JumpList();
        list.ShowRecentCategory = true;
        list.ShowFrequentCategory = true;
        JumpList.SetJumpList(Application.Current, list);
        list?.JumpItems?.Add(update);
        list?.JumpItems?.Add(scan);
        list.Apply();
    }

    private List<string> GetAllFilesFromPaths(List<string> paths, Func<string, bool> filter = null)
    {
        List<string> allFiles = [];
        try
        {
            foreach (string path in paths)
            {
                if (Directory.Exists(path))
                {
                    IEnumerable<string> files = FastFileSearch.EnumerateFilepaths(path);
                    if (filter is not null)
                    {
                        files = files.Where(filter);
                    }
                    allFiles.AddRange(files);
                    files = null;
                }
            }
            return allFiles;
        }
        catch (UnauthorizedAccessException)
        {
            return allFiles;
        }
    }

    private async Task<string> GetBarcodeFromBitmapFrame(BitmapFrame bitmapframe)
    {
        if (bitmapframe is null)
        {
            return null;
        }
        QrCode.QrCode qrcode = new();
        return await Task.Run(() => qrcode.GetImageBarcodeResult(bitmapframe));
    }

    private async Task<ObservableCollection<ContributionData>> GetContributionData(List<ScannerFileDatas> files, DateTime first, DateTime last)
    {
        try
        {
            ObservableCollection<ContributionData> contributiondata = [];
            for (DateTime? date = first; date <= last; date = date.Value.AddDays(1))
            {
                if (!files.Select(z => z.ParentDate).Contains(date.Value))
                {
                    contributiondata.Add(new ExtendedContributionData { ContrubutionDate = date, Count = 0 });
                }
            }

            foreach (IGrouping<DateTime, Scanner> file in files.GroupBy(item => item.ParentDate, item => item.Scanner))
            {
                contributiondata.Add(new ExtendedContributionData { Name = file.Select(z => z.FileName), ContrubutionDate = file?.Key, Count = file.Count() });
            }

            IOrderedEnumerable<ContributionData> collection = contributiondata.Where(z => z.ContrubutionDate >= first && z.ContrubutionDate <= last).OrderBy(z => z.ContrubutionDate);
            return [.. collection];
        }
        catch (Exception ex)
        {
            await WriteToLogFile($@"{ProfileFolder}\{ErrorFile}", ex?.Message);
        }
        return null;
    }

    private async Task<List<ScannerFileDatas>> GetContributionFilesAsync()
    {
        return await Task.Run(
            () => Dosyalar?.Where(scanner => File.Exists(scanner.FileName) && Directory.GetParent(scanner.FileName) is not null)
            .Select(
                scanner =>
                {
                    string parentDirectoryName = Directory.GetParent(scanner.FileName).Name;
                    _ = DateTime.TryParse(parentDirectoryName, out DateTime parsedDateTime);
                    return new ScannerFileDatas() { Scanner = scanner, ParentDate = parsedDateTime };
                })
            .ToList());
    }

    private Tuple<XmlLanguage, string> GetLanguageSettings(string lang)
    {
        return lang switch
        {
            "" or "TÜRKÇE" => Tuple.Create(XmlLanguage.GetLanguage("tr-TR"), "Turkish"),
            "ENGLISH" => Tuple.Create(XmlLanguage.GetLanguage("en-US"), "English"),
            "FRANÇAIS" => Tuple.Create(XmlLanguage.GetLanguage("fr-FR"), "French"),
            "ITALIANO" => Tuple.Create(XmlLanguage.GetLanguage("it-IT"), "Italian"),
            "عربي" or "فلسطين" or "لبنان" => Tuple.Create(XmlLanguage.GetLanguage("ar-AR"), "Arabic"),
            "РУССКИЙ" => Tuple.Create(XmlLanguage.GetLanguage("ru-RU"), "Russian"),
            "DEUTSCH" => Tuple.Create(XmlLanguage.GetLanguage("de-DE"), "German"),
            "日本" => Tuple.Create(XmlLanguage.GetLanguage("ja-JP"), "Japanese"),
            "DUTCH" or "BELGIË" => Tuple.Create(XmlLanguage.GetLanguage("nl-NL"), "Dutch"),
            "CZECH" => Tuple.Create(XmlLanguage.GetLanguage("cs-CZ"), "Czech"),
            "ESPAÑOL" => Tuple.Create(XmlLanguage.GetLanguage("es-ES"), "Spanish"),
            "中國人" => Tuple.Create(XmlLanguage.GetLanguage("zh-CN"), "Chinese"),
            "УКРАЇНСЬКА" => Tuple.Create(XmlLanguage.GetLanguage("uk-UA"), "Ukrainian"),
            "ΕΛΛΗΝΙΚΑ" => Tuple.Create(XmlLanguage.GetLanguage("el"), "Greek"),
            "AZƏRBAYCAN" => Tuple.Create(XmlLanguage.GetLanguage("az"), "Azerbaijani"),
            "БЕЛАРУСКАЯ" => Tuple.Create(XmlLanguage.GetLanguage("be"), "Belarusian"),
            "БЪЛГАРСКИ" => Tuple.Create(XmlLanguage.GetLanguage("bg"), "Bulgarian"),
            "DANSK" => Tuple.Create(XmlLanguage.GetLanguage("da"), "Danish"),
            "HRVATSKI" => Tuple.Create(XmlLanguage.GetLanguage("hr"), "Croatian"),
            "भारतीय" => Tuple.Create(XmlLanguage.GetLanguage("gu"), "Hindi"),
            "PORTUGUÊS" => Tuple.Create(XmlLanguage.GetLanguage("pt"), "Portuguese"),
            "INDONESIA" => Tuple.Create(XmlLanguage.GetLanguage("id"), "Indonesian"),
            "ՀԱՅԵՐԵՆ" => Tuple.Create(XmlLanguage.GetLanguage("hy"), "Armenian"),
            "ROMÂNĂ" => Tuple.Create(XmlLanguage.GetLanguage("ro"), "Romanian"),
            "MAGYAR" => Tuple.Create(XmlLanguage.GetLanguage("hu"), "Hungarian"),
            "SVENSKA" => Tuple.Create(XmlLanguage.GetLanguage("sv"), "Swedish"),
            "SUOMI" => Tuple.Create(XmlLanguage.GetLanguage("fi"), "Finnish"),
            "MALAYSIAN" => Tuple.Create(XmlLanguage.GetLanguage("ms"), "Malay"),
            "ایرانی" => Tuple.Create(XmlLanguage.GetLanguage("fa"), "Persian"),
            "МАКЕДОНСКИ" => Tuple.Create(XmlLanguage.GetLanguage("mk"), "Macedonian"),
            "ქართველი" => Tuple.Create(XmlLanguage.GetLanguage("ka"), "Georgian"),
            "한국인" => Tuple.Create(XmlLanguage.GetLanguage("ko"), "Korean"),
            "UZBEK" => Tuple.Create(XmlLanguage.GetLanguage("uz"), "Uzbek"),
            "TÜRKMEN" => Tuple.Create(XmlLanguage.GetLanguage("tk"), "Turkmen"),
            _ => Tuple.Create(XmlLanguage.GetLanguage("en-US"), "English")
        };
    }
    private long GetTotalFileSizeMB(string[] files)
    {
        return (files?.Aggregate(0L, (accumulator, item) => accumulator += new FileInfo(item).Length) / 1024 / 1024) ?? 0;
    }

    private async Task<ObservableCollection<UnindexedData>> GetUnindexedFileData()
    {
        try
        {

            List<string> unindexedfileextensions = [".pdf", ".webp", ".tiff", ".tif", ".jpg", ".jpe", ".gif", ".jpeg", ".jfif", ".png", ".bmp", ".docx", ".xlsx", ".xls", ".xlsb", ".csv", ".ods", ".odt", ".zip", ".rar", ".7z", ".tar", ".arj", ".gzip", ".j2k", ".jb2", ".jb2zip"];
            HashSet<string> scannerunindexedfiles = (await GetScannerFileData())?.Where(z => unindexedfileextensions.Contains(Path.GetExtension(z?.FileName?.ToLowerInvariant()))).Select(z => z.FileName).ToHashSet();
            using AppDbContext context = new();
            List<string> scannedDatabaseFiles = await context?.Data?.AsNoTracking()?.Select(x => x.FileName).ToListAsync();
            if (scannerunindexedfiles is not null && scannedDatabaseFiles is not null)
            {
                List<UnindexedData> UnindexedFiles = [.. scannerunindexedfiles.Except(scannedDatabaseFiles).Select(z => new UnindexedData { FileName = z })];
                foreach (UnindexedData item in UnindexedFiles)
                {
                    string fileType = GetFileType(item.FileName, new SHFILEINFO());
                    if (!FilterTypes.Any(t => t.Name == fileType))
                    {
                        CheckBoxItem checkboxitem = new() { Content = item.FileName, Name = fileType };
                        checkboxitem.PropertyChanged += UnindexedCheckBoxItem_PropertyChanged;
                        FilterTypes.Add(checkboxitem);
                    }
                }
                return [.. UnindexedFiles];
            }
        }
        catch (Exception)
        {
            return null;
        }

        return null;
    }

    private async Task<StringBuilder> GetXlsFileContentAsync(string unIndexedFile)
    {
        using FileStream fileStream = File.Open(unIndexedFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        XlsxViewer xlsxViewer = new();
        StringBuilder ocrTextBuilder = new();
        DataTableCollection datatablecollection = await xlsxViewer.GetDataTableCollection(fileStream, unIndexedFile);
        foreach (DataTable dataTable in datatablecollection)
        {
            foreach (DataRow row in dataTable.Rows)
            {
                string rowString = string.Join("\t", dataTable.Columns.OfType<DataColumn>().Select(col => row[col]?.ToString() ?? string.Empty));
                _ = ocrTextBuilder.Append(rowString).Append(" ");
            }
        }
        return ocrTextBuilder;
    }

    private async Task<ObservableCollection<ReminderData>> GörülenReminderYükle()
    {
        try
        {
            using AppDbContext context = new();
            List<ReminderData> reminders = await context.ReminderData.AsNoTracking().Where(z => z.Seen).OrderBy(z => z.Tarih).ToListAsync();
            return [.. reminders];
        }
        catch (Exception)
        {
            return null;
        }
    }

    private async void GpScannerViewModel_PropertyChanged(object sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is "BaşlangıçTarihi" or "BitişTarihi")
        {
            if (!string.IsNullOrWhiteSpace(AramaMetni))
            {
                AramaMetni = string.Empty;
            }
            if (MainWindow.cvs.View is not null)
            {
                MainWindow.cvs.View.Filter = FilterDate;
                DrawFileSizeGraph(Settings.Default.ShowFileSizeGraph);
            }
        }

        if (e.PropertyName is "AramaMetni" && string.IsNullOrWhiteSpace(AramaMetni))
        {
            OnPropertyChanged(nameof(BaşlangıçTarihi));
        }

        if (e.PropertyName is "SelectedContribution" && SelectedContribution is not null)
        {
            BaşlangıçTarihi = BitişTarihi = (DateTime)SelectedContribution.ContrubutionDate;
        }

        if (e.PropertyName is "SeçiliDil")
        {
            TranslationSource.Instance.CurrentCulture = SplashViewModel.ChangeApplicationLanguage(SeçiliDil);
            CalendarLang = GetLanguageSettings(SeçiliDil).Item1;
            TesseractViewModel.SeçiliDil = GetLanguageSettings(SeçiliDil).Item2;
            LangFlowDirection = ChangeApplicationFlowDirection(SeçiliDil);
            Settings.Default.DefaultLang = SeçiliDil;
        }

        if (e.PropertyName is "LangFlowDirection")
        {
            Application.Current?.Windows?.OfType<Window>()?.ToList()?.ForEach(z => z.FlowDirection = LangFlowDirection);
        }

        if (e.PropertyName is "CheckedPdfCount")
        {
            ObservableCollection<string> burnfiles = [];
            ObservableCollection<BatchPdfData> compressedfiles = [];
            foreach (Scanner item in Dosyalar?.Where(z => File.Exists(z.FileName) && z.Seçili))
            {
                burnfiles.Add(item.FileName);
                if (Path.GetExtension(item.FileName.ToLowerInvariant()) == ".pdf")
                {
                    compressedfiles.Add(new BatchPdfData() { Filename = item.FileName });
                }
            }
            BurnFiles = burnfiles;
            CompressedFiles = compressedfiles;
            TotalFileSize = GetTotalFileSizeMB([.. BurnFiles.Where(File.Exists)]);
        }

        if (e.PropertyName is "SelectedContributionYear")
        {
            List<ScannerFileDatas> files = await GetContributionFilesAsync();
            if (files?.Any() == true)
            {
                DateTime firstdate = new(SelectedContributionYear, 1, 1);
                DateTime lastdate = new(SelectedContributionYear, 12, 31);
                ContributionData = await GetContributionData(files, firstdate, lastdate);
                ContributionData todaycontribution = ContributionData?.FirstOrDefault(item => item.ContrubutionDate == DateTime.Today);
                _ = todaycontribution?.Stroke = new SolidColorBrush(Colors.Blue);
                ContributionDocumentCount = ContributionData?.Sum(z => z.Count) ?? 0;
            }
        }

        if (e.PropertyName is "SelectedSize")
        {
            Settings.Default.PreviewIndex = SelectedSize;
        }

        if (e.PropertyName is "ContributionMonthYear" && LoadGroupFilesMonth.CanExecute(null))
        {
            LoadGroupFilesMonth.Execute(null);
        }

        if (e.PropertyName is "SearchDocumentFilterDialogIsOpen" && !SearchDocumentFilterDialogIsOpen)
        {
            SupportedExtensions.LoadFileFiltersCheckboxes();
            if (!string.IsNullOrWhiteSpace(AramaMetni))
            {
                OnPropertyChanged(nameof(AramaMetni));
            }
        }
    }

    private void InitializeBatchFiles(out List<string> files, out int slicecount, out Scanner scanner, out List<Task> Tasks)
    {
        files = [.. FastFileSearch.EnumerateFilepaths(BatchFolder).Where(file => BatchSupportedExtensions?.BatchImageFileExtensions.Any(z => z.Checked && z.Name == Path.GetExtension(file).ToLowerInvariant()) == true)];
        slicecount = files.Count > Settings.Default.ProcessorCount ? files.Count / Settings.Default.ProcessorCount : 1;
        scanner = ScannerService.GetScanner();
        scanner.ProgressState = TaskbarItemProgressState.Normal;
        BatchTxtOcrs = [];
        Tasks = [];
        ocrcancellationToken = new CancellationTokenSource();
    }

    private bool IsFileLocked(string filePath)
    {
        try
        {
            new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.None).Dispose();
            return false;
        }
        catch (IOException)
        {
            return true;
        }
    }

    private bool IsValidHttpAddress(string address)
    {
        const string pattern = @"^(https?|ftp):\/\/[^\s/$.?#].[^\s]*$";
        return Regex.IsMatch(address, pattern);
    }

    private bool IsWin7OrAbove()
    {
        Version os = Environment.OSVersion.Version;
        return os?.Major > 6 || (os?.Major == 6 && os?.Minor >= 1);
    }

    private async Task LoadRemainderDatas()
    {
        ScannerData = new ScannerData { Reminder = await Task.Run(ReminderYükle), GörülenReminder = await Task.Run(GörülenReminderYükle) };

        if (Settings.Default.NotifyCalendar && ScannerData?.Reminder?.Any(z => z.Tarih < DateTime.Today.AddDays(Settings.Default.NotifyCalendarDateValue)) == true)
        {
            CalendarPanelIsExpanded = true;
        }
    }

    private async Task LogErrorAsync(Exception ex)
    {
        await LogSemaphore.WaitAsync();
        try
        {
            await WriteToLogFile($@"{ProfileFolder}\{ErrorFile}", ex?.Message);
        }
        finally
        {
            _ = LogSemaphore.Release();
        }
    }

    private ObservableCollection<TessFiles> OrderBatchFiles(ObservableCollection<TessFiles> batchFolderProcessedFileList)
    {
        return [.. batchFolderProcessedFileList.OrderBy(z => z.Name, new StrCmpLogicalComparer())];
    }

    private async Task<string> ProcessFileAsync(string unIndexedFile, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string extension = Path.GetExtension(unIndexedFile.ToLowerInvariant());
        StringBuilder ocrTextBuilder = new();
        ObservableCollection<OcrData> ocrData;
        switch (extension)
        {
            case ".pdf" when PdfViewer.PdfViewer.IsValidPdfFile(unIndexedFile):
                cancellationToken.ThrowIfCancellationRequested();
                _ = ocrTextBuilder.Append(await ProcessPdfFileAsync(unIndexedFile, cancellationToken));
                break;

            case ".docx":
                cancellationToken.ThrowIfCancellationRequested();
                using (FileStream fileStream = new(unIndexedFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    using DocX document = DocX.Load(fileStream);
                    _ = ocrTextBuilder.Append(document.Text);
                }

                break;

            case ".odt":
                cancellationToken.ThrowIfCancellationRequested();
                _ = ocrTextBuilder.Append(OdtReader.ParseOdtFile(unIndexedFile));
                break;

            case ".xlsx" or ".xls" or ".xlsb" or ".csv" or ".ods":
                cancellationToken.ThrowIfCancellationRequested();
                _ = await Application.Current.Dispatcher
                .InvokeAsync(
                    async () =>
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        return await GetXlsFileContentAsync(unIndexedFile);
                    })
                .Task;
                break;

            case ".webp":
                cancellationToken.ThrowIfCancellationRequested();
                WebP webP = new();
                ocrData = await webP
                    .Load(unIndexedFile)
                .ToBitmapImage(ImageFormat.Jpeg)
                .ToTiffJpegByteArray(Format.Jpg)
                .OcrAsync(Settings.Default.DefaultTtsLang);
                _ = ocrTextBuilder.Append(string.Join(" ", ocrData?.Select(z => z.Text)));
                break;

            case ".zip" or ".rar" or ".7z" or ".tar" or ".arj" or ".gzip" or ".jb2zip":
                cancellationToken.ThrowIfCancellationRequested();
                _ = ocrTextBuilder.Append(unIndexedFile);
                break;

            case ".jb2":
                cancellationToken.ThrowIfCancellationRequested();
                Jb2FileHandler jb2FileHandler = new();
                BitmapFrame jb2BitmapFrame = await jb2FileHandler.LoadImageAsync(unIndexedFile);
                ocrData = await jb2BitmapFrame.ToTiffJpegByteArray(Format.Tiff).OcrAsync(Settings.Default.DefaultTtsLang);
                _ = ocrTextBuilder.Append(string.Join(" ", ocrData?.Select(z => z.Text)));
                break;

            case ".j2k":
                cancellationToken.ThrowIfCancellationRequested();
                J2kFileHandler j2KFileHandler = new();
                BitmapFrame j2kBitmapFrame = await j2KFileHandler.LoadImageAsync(unIndexedFile);
                ocrData = await j2kBitmapFrame.ToTiffJpegByteArray(Format.Jpg).OcrAsync(Settings.Default.DefaultTtsLang);
                _ = ocrTextBuilder.Append(string.Join(" ", ocrData?.Select(z => z.Text)));
                break;

            default:
                cancellationToken.ThrowIfCancellationRequested();
                ocrData = await unIndexedFile.OcrAsync(Settings.Default.DefaultTtsLang);
                _ = ocrTextBuilder.Append(string.Join(" ", ocrData?.Select(z => z.Text)));
                break;
        }

        cancellationToken.ThrowIfCancellationRequested();
        return ocrTextBuilder.ToString();
    }

    private async Task<string> ProcessPdfFileAsync(string unIndexedFile, CancellationToken cancellationToken = default)
    {
        StringBuilder ocrTextBuilder = new();
        cancellationToken.ThrowIfCancellationRequested();
        if (OcrAllPdfPages)
        {
            using (PdfDocument pdfDocument = await TwainCtrl.PdfImportViewer
            .GenerateOcredPdfPage(unIndexedFile, UnIndexedPdfOcrDpi, Settings.Default.DefaultTtsLang, progress => OcrAllPdfPagesProgress = progress, false, Math.Max(1, Environment.ProcessorCount / 3), cancellationToken))
            {
                cancellationToken.ThrowIfCancellationRequested();
                pdfDocument.Save(unIndexedFile);
            }

            cancellationToken.ThrowIfCancellationRequested();

            using (PdfiumViewer.PdfDocument document = PdfiumViewer.PdfDocument.Load(unIndexedFile))
            {
                cancellationToken.ThrowIfCancellationRequested();
                ocrTextBuilder = AppendPdfText(document);
            }

            OcrAllPdfPagesProgress = 0;
            return ocrTextBuilder.ToString();
        }

        if (Settings.Default.OcrContentUseInternalPdfContent)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using PdfiumViewer.PdfDocument document = PdfiumViewer.PdfDocument.Load(unIndexedFile);
            _ = ocrTextBuilder.Append(document.GetPdfText(0));
            return ocrTextBuilder.ToString();
        }

        using (PdfDocument pdfDocument = await TwainCtrl.PdfImportViewer
        .GenerateOcredPdfPage(unIndexedFile, UnIndexedPdfOcrDpi, Settings.Default.DefaultTtsLang, progress => OcrAllPdfPagesProgress = progress, true, Math.Max(1, Environment.ProcessorCount / 3), cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            pdfDocument.Save(unIndexedFile);
        }

        cancellationToken.ThrowIfCancellationRequested();

        using (PdfiumViewer.PdfDocument document = PdfiumViewer.PdfDocument.Load(unIndexedFile))
        {
            cancellationToken.ThrowIfCancellationRequested();
            ocrTextBuilder = AppendPdfText(document);
        }

        OcrAllPdfPagesProgress = 0;
        return ocrTextBuilder.ToString();
    }

    private void RegisterSimplePdfFileWatcher()
    {
        List<string> folders = [.. Settings.Default.AdditionalIndexFolders.OfType<string>(), Twainsettings.Settings.Default.AutoFolder,];
        MultiFolderWatcher.Watch(this, folders);
    }

    private async Task<ObservableCollection<ReminderData>> ReminderYükle()
    {
        try
        {
            using AppDbContext context = new();
            List<ReminderData> reminders = await context.ReminderData.AsNoTracking().Where(z => z.Tarih >= DateTime.Today && !z.Seen).OrderBy(z => z.Tarih).ToListAsync();
            return [.. reminders];
        }
        catch (Exception)
        {
            return null;
        }
    }

    private void RunAtStartup(bool isChecked, string appname = "GPSCANNER")
    {
        try
        {
            using RegistryKey registryKey = Registry.CurrentUser?.OpenSubKey("SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Run", true);
            if (isChecked)
            {
                registryKey?.SetValue(appname, $@"""{Process.GetCurrentProcess().MainModule.FileName}"" /silent");
            }
            else
            {
                if (registryKey?.GetValue(appname) is not null)
                {
                    registryKey?.DeleteValue(appname);
                }
            }
        }
        catch (Exception ex)
        {
            ExtendedMessageBox extendedMessageBox = new();
            extendedMessageBox.ShowDialog(WindowService.GetFirstWindow(), ex.Message, AppName);
        }
    }

    private void RunIdleIndexOperation()
    {
        if (Settings.Default.ApplyIdleIndexOcr)
        {
            ıdleTimeIndexer.StartIdleOcrTimer();
        }
        else
        {
            ıdleTimeIndexer.StopIdleOcrTimer();
        }
    }

    private async Task SaveOcrTextToFileAsync(string fileName, string ocrText)
    {
        using AppDbContext context = new();
        _ = context.Data.Add(new Data { FileName = fileName, FileContent = ocrText });
        ocrText = null;
        _ = await context.SaveChangesAsync();
    }

    private void UnindexedCheckBoxItem_PropertyChanged(object sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not "IsChecked" || UnindexedFilesDialogView.cvs.View is null)
        {
            return;
        }
        CollectionViewSource cvs = UnindexedFilesDialogView.cvs;
        bool anyChecked = FilterTypes?.Any(z => z.IsChecked) == true;
        if (!anyChecked)
        {
            cvs.View.Filter = null;
            return;
        }
        cvs.View.Filter = x =>
                          {
                              if (x is UnindexedData item)
                              {
                                  string fileType = GetFileType(item.FileName, new SHFILEINFO());
                                  return FilterTypes.Any(z => z.IsChecked && fileType == z.Name);
                              }
                              return false;
                          };
    }

    private DocX WriteDocxFile(ObservableCollection<OcrData> ocrdata, string filename)
    {
        DocX document = DocX.Create(filename);
        document.SetDefaultFont(new Xceed.Document.NET.Font("Times New Roman"), 12d);
        foreach (OcrData item in ocrdata)
        {
            Xceed.Document.NET.Paragraph paragraph = document.InsertParagraph();
            paragraph.Append(item.Text).FontSize(12).Alignment = Xceed.Document.NET.Alignment.both;
            paragraph.IndentationFirstLine = (float)(1.25 / TwainCtrl.Inch * 72);
        }
        return document;
    }

    internal class ScannerFileDatas()
    {
        public DateTime ParentDate { get; set; }

        public Scanner Scanner { get; set; }
    }
}