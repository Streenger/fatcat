/*
 * This file is part of TinyOPDS server project
 * https://github.com/sensboston/tinyopds
 *
 * Copyright (c) 2013-2025 SeNSSoFT
 * SPDX-License-Identifier: MIT
 *
 * TinyOPDS main UI thread 
 *
 */

using System;
using System.IO;
using System.ComponentModel;
using System.Linq;
using System.Windows.Forms;
using System.Threading;
using System.Net;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Drawing;
using System.Threading.Tasks;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;

using UPnP;

using TinyOPDS.Data;
using TinyOPDS.Scanner;
using TinyOPDS.Server;
using TinyOPDS.Properties;

namespace TinyOPDS
{
    public partial class MainForm : Form
    {
        OPDSServer server;
        Thread serverThread;
        readonly FileScanner scanner = new FileScanner();
        readonly Watcher watcher;
        DateTime scanStartTime;
        readonly UPnPController upnpController = new UPnPController();
        readonly NotifyIcon notifyIcon = new NotifyIcon();
        readonly BindingSource bs = new BindingSource();
        readonly System.Windows.Forms.Timer updateCheckerTimer = new System.Windows.Forms.Timer();
        readonly UpdateChecker updateChecker = new UpdateChecker();
        string updateUrl = string.Empty;

        int fb2Count, epubCount, skippedFiles, invalidFiles, dups;

        private readonly List<Book> pendingBooks = new List<Book>();
        private readonly object batchLock = new object();
        private BlockingCollection<List<Book>> batchQueue;
        private Task batchWriterTask;
        private volatile bool batchStopRequested;
        private DateTime lastBookUiUpdate = DateTime.MinValue;
        private const int MaxQueuedBatches = 8;

        private Dictionary<string, bool> opdsStructure;
        private bool isLoading = false;

        private const string urlTemplate = "http://{0}:{1}/{2}";

        #region Initialization and startup

        public MainForm()
        {
            Log.SaveToFile = Settings.Default.SaveLogToDisk;

            AppDomain currentDomain = AppDomain.CurrentDomain;
            currentDomain.UnhandledException += CurrentDomain_UnhandledException;

            Log.WriteLine("FatCatOPDS version {0}.{1} started", Utils.Version.Major, Utils.Version.Minor);

            InitializeComponent();

            float dpiScale = 1.0f;
            using (Graphics g = CreateGraphics())
            {
                dpiScale = g.DpiX / 96f;
            }
            ConfigureAdaptiveLayout(dpiScale);

            treeViewOPDS.ShowLines = true;
            treeViewOPDS.Font = new Font(Font.FontFamily, Font.Size, Font.Style);
            treeViewOPDS.Indent = Math.Max(18, (int)(20 * dpiScale));
            treeViewOPDS.ItemHeight = Math.Max(22, Font.Height + (int)(6 * dpiScale));
            if (Utils.IsLinux) treeViewOPDS.Font = new Font("DejaVu Sans", 20, FontStyle.Regular);

            interfaceCombo.DataSource = UPnPController.LocalInterfaces;
            BindSafeSelectedIndex(interfaceCombo, "LocalInterfaceIndex", v => Settings.Default.LocalInterfaceIndex = v);
            BindSafeSelectedIndex(logVerbosity, "LogLevel", v => Settings.Default.LogLevel = v);
            BindSafeSelectedIndex(updateCombo, "UpdatesCheck", v => Settings.Default.UpdatesCheck = v);

            PerformLayout();

            Icon = Resources.trayIcon;
            notifyIcon.ContextMenuStrip = contextMenuStrip;
            notifyIcon.Icon = Resources.trayIcon;
            notifyIcon.MouseClick += NotifyIcon1_MouseClick;
            notifyIcon.BalloonTipClicked += NotifyIcon_BalloonTipClicked;
            notifyIcon.BalloonTipClosed += NotifyIcon_BalloonTipClosed;

            Localizer.Init();
            Localizer.AddMenu(contextMenuStrip);
            langCombo.SelectedValueChanged -= new EventHandler(LangCombo_SelectedValueChanged);
            langCombo.DataSource = Localizer.Languages.ToArray();
            langCombo.SelectedValueChanged += new EventHandler(LangCombo_SelectedValueChanged);

            LoadSettings();

            updateCheckerTimer.Interval = 1000 * 60;
            // Auto-update checks are disabled in FatCatOPDS (do not ping upstream sensboston/tinyopds)
            Settings.Default.UpdatesCheck = 0;

            bs.AddingNew += Bs_AddingNew;
            bs.AllowNew = true;
            bs.DataSource = HttpProcessor.Credentials;
            dataGridView1.DataSource = bs;
            dataGridView1.Columns[0].HeaderText = Localizer.Text("User");
            dataGridView1.Columns[1].HeaderText = Localizer.Text("Password");
            bs.CurrentItemChanged += Bs_CurrentItemChanged;
            dataGridView1.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill;
            foreach (DataGridViewColumn col in dataGridView1.Columns)
            {
                col.MinimumWidth = 100;
                col.FillWeight = 100;
            }

            Library.LibraryPath = Settings.Default.LibraryPath.SanitizePathName();

            InitializeSQLiteDatabase();

            Library.LibraryLoaded += (_, __) =>
            {
                UpdateInfo();
                watcher.DirectoryToWatch = Library.LibraryPath;
                watcher.IsEnabled = Settings.Default.WatchLibrary;
            };

            watcher = new Watcher(Library.LibraryPath);
            watcher.OnBookAdded += (object sender, BookAddedEventArgs e) =>
            {
                if (e.BookType == BookType.FB2) fb2Count++; else epubCount++;
                UpdateInfo();
                Log.WriteLine(LogLevel.Info, "Added: \"{0}\"", e.BookPath);
            };
            watcher.OnInvalidBook += (_, __) =>
            {
                invalidFiles++;
                UpdateInfo();
            };
            watcher.OnFileSkipped += (object _sender, FileSkippedEventArgs _e) =>
            {
                skippedFiles = _e.Count;
                UpdateInfo();
            };

            watcher.OnBookDeleted += (object sender, BookDeletedEventArgs e) =>
            {
                UpdateInfo();
                Log.WriteLine(LogLevel.Info, "Deleted: \"{0}\"", e.BookPath);
            };
            watcher.IsEnabled = false;

            intLink.Text = string.Format(urlTemplate, upnpController.LocalIP.ToString(), Settings.Default.ServerPort, rootPrefix.Text);
            intWebLink.Text = string.Format(urlTemplate, upnpController.LocalIP.ToString(), Settings.Default.ServerPort, string.Empty);

            InitializeHttpsControls();
            CaddyManager.StatusChanged += (_, __) =>
            {
                if (IsHandleCreated && !IsDisposed)
                {
                    try { BeginInvoke((MethodInvoker)UpdateHttpsStatus); } catch { }
                }
            };
            AcmeCertificateManager.CertificateRenewed += newCert =>
            {
                server?.UpdateHttpsCertificate(newCert);
                if (IsHandleCreated && !IsDisposed)
                {
                    try { BeginInvoke((MethodInvoker)UpdateHttpsStatus); } catch { }
                }
            };

            StartHttpServer();
            IpFirewall.Configure(Settings.Default.FirewallBlacklistPath);
            IpFirewall.RulesReloaded += (_, __) =>
            {
                if (IsHandleCreated && !IsDisposed)
                {
                    try { BeginInvoke((MethodInvoker)UpdateFirewallStatus); } catch { }
                }
            };
            UpdateFirewallStatus();

            HttpServer.ServerStatistics.StatisticsUpdated += (_, __) =>
            {
                if (!IsHandleCreated || IsDisposed)
                    return;
                BeginInvoke((MethodInvoker)delegate
                {
                    statRequests.Text = HttpServer.ServerStatistics.GetRequests.ToString();
                    statBooks.Text = HttpServer.ServerStatistics.BooksSent.ToString();
                    statImages.Text = HttpServer.ServerStatistics.ImagesSent.ToString();
                    statUniqueClients.Text = HttpServer.ServerStatistics.UniqueClientsCount.ToString();
                    statGoodLogins.Text = HttpServer.ServerStatistics.SuccessfulLoginAttempts.ToString();
                    statWrongLogins.Text = HttpServer.ServerStatistics.WrongLoginAttempts.ToString();
                    statBannedClients.Text = (HttpServer.ServerStatistics.BannedClientsCount + AuthRateLimiter.BannedCount).ToString();
                    statFirewallBlocked.Text = HttpServer.ServerStatistics.FirewallBlocked.ToString();
                    UpdateFirewallStatus();
                });
            };

            scanStartTime = DateTime.Now;
            notifyIcon.Visible = Settings.Default.CloseToTray;

            InitializeOPDSStructure();
            LoadOPDSSettings();
            BuildOPDSTree();
            InitializeFatCatBrandingAndAdminUi();
        }

        private void MainForm_Load(object sender, EventArgs e)
        {
            upnpController.DiscoverCompleted += UpnpController_DiscoverCompleted;
            upnpController.DiscoverAsync(Settings.Default.UseUPnP);

            UpdateInfo();
            RefreshCatalogOptionSizes();
            LayoutSecurityTab();
            LayoutAuthTab();
            databaseFileName.Text = "books.sqlite";
            normalSize = Size;
            normalLocation = Location;
            Move += MainForm_Move;

            if (Settings.Default.StartMinimized && Settings.Default.CloseToTray)
            {
                WindowState = FormWindowState.Minimized;
                Visible = false;
                notifyIcon.Visible = true;
            }
        }

        void CurrentDomain_UnhandledException(object sender, UnhandledExceptionEventArgs args)
        {
            if (args != null)
            {
                Exception e = (Exception)args.ExceptionObject;
                if (e != null)
                {
                    Log.WriteLine(LogLevel.Error, "{2}: {0}\nStack trace: {1}", e.Message, e.StackTrace, args.IsTerminating ? "Fatal exception" : "Unhandled exception");
                }
                else
                {
                    Log.WriteLine(LogLevel.Error, "Unhandled exception, args.ExceptionObject is null");
                }
            }
            else
            {
                Log.WriteLine(LogLevel.Error, "Unhandled exception, args is null");
            }
        }

        void UpnpController_DiscoverCompleted(object sender, EventArgs e)
        {
            if (!IsDisposed && upnpController != null)
            {
                BeginInvoke((MethodInvoker)delegate
                {
                    extLink.Text = string.Format(urlTemplate, upnpController.ExternalIP.ToString(), Settings.Default.ServerPort, Settings.Default.RootPrefix);
                    extWebLink.Text = string.Format(urlTemplate, upnpController.ExternalIP.ToString(), Settings.Default.ServerPort, string.Empty);
                    if (string.IsNullOrWhiteSpace(httpsExternalIp.Text) && upnpController.ExternalIP != null)
                    {
                        string extIp = upnpController.ExternalIP.ToString();
                        if (!string.IsNullOrWhiteSpace(extIp) && extIp != "0.0.0.0")
                        {
                            httpsExternalIp.Text = extIp;
                            Settings.Default.HttpsExternalIP = extIp;
                            Settings.Default.Save();
                            UpdateHttpsStatus();
                        }
                    }
                    if (upnpController.UPnPReady)
                    {
                        openPort.Enabled = true;
                        if (Settings.Default.OpenNATPort) OpenPort_CheckedChanged(this, null);
                    }
                });
            }
        }

        #endregion

        #region SQLite initialization

        private void InitializeSQLiteDatabase()
        {
            try
            {
                string libraryPath = Settings.Default.LibraryPath.SanitizePathName();
                string sqliteDbPath = GetSQLiteDatabasePath();

                Log.WriteLine("Initializing SQLite database...");
                Log.WriteLine("Library path: {0}", libraryPath);
                Log.WriteLine("SQLite database: {0}", sqliteDbPath);

                Library.LibraryPath = libraryPath;
                Library.Initialize(sqliteDbPath);

                Log.WriteLine("SQLite database successfully initialized");
            }
            catch (Exception ex)
            {
                Log.WriteLine(LogLevel.Error, "Error initializing SQLite: {0}", ex.Message);
            }
        }

        private string GetSQLiteDatabasePath()
        {
            return Path.Combine(Utils.ServiceFilesLocation, "books.sqlite");
        }

        #endregion

        #region Batch processing methods

        private void EnsureBatchWriterStarted()
        {
            lock (batchLock)
            {
                if (batchWriterTask != null && !batchWriterTask.IsCompleted && batchQueue != null && !batchQueue.IsAddingCompleted)
                    return;

                batchStopRequested = false;
                var queue = new BlockingCollection<List<Book>>(MaxQueuedBatches);
                batchQueue = queue;
                batchWriterTask = Task.Run(() =>
                {
                    foreach (var batch in queue.GetConsumingEnumerable())
                    {
                        ProcessBooksBatch(batch);
                    }
                });
            }
        }

        private bool AddBookToBatch(Book book)
        {
            List<Book> readyBatch = null;
            BlockingCollection<List<Book>> targetQueue = null;

            lock (batchLock)
            {
                pendingBooks.Add(book);

                int batchSize = Math.Max(1, Settings.Default.BatchSize);
                if (pendingBooks.Count >= batchSize)
                {
                    if (batchWriterTask == null || batchWriterTask.IsCompleted || batchQueue == null || batchQueue.IsAddingCompleted)
                    {
                        batchStopRequested = false;
                        batchQueue = new BlockingCollection<List<Book>>(MaxQueuedBatches);
                        var q = batchQueue;
                        batchWriterTask = Task.Run(() =>
                        {
                            foreach (var b in q.GetConsumingEnumerable())
                            {
                                ProcessBooksBatch(b);
                            }
                        });
                    }

                    readyBatch = new List<Book>(pendingBooks);
                    pendingBooks.Clear();
                    targetQueue = batchQueue;
                }
            }

            if (readyBatch != null && targetQueue != null)
            {
                // Backpressure: scanner waits cleanly if DB writer already has MaxQueuedBatches buffered
                while (!batchStopRequested)
                {
                    try
                    {
                        if (targetQueue.TryAdd(readyBatch, 100))
                            break;
                    }
                    catch (InvalidOperationException)
                    {
                        // Queue was completed by stop; flush synchronously as fallback
                        ProcessBooksBatch(readyBatch);
                        break;
                    }
                }
            }

            return true;
        }

        private void ProcessBooksBatch(List<Book> booksToProcess)
        {
            if (booksToProcess == null || booksToProcess.Count == 0) return;

            try
            {
                var batchResult = Library.AddBatch(booksToProcess);

                if (Settings.Default.NormalizeLibrary && batchResult.DuplicateFiles != null)
                    NormalizationCollector.AddDuplicates(batchResult.DuplicateFiles);

                if (batchResult.Duplicates > 0 || batchResult.Errors > 0)
                {
                    int booksToSubtract = batchResult.Duplicates + batchResult.Errors;

                    System.Threading.Interlocked.Add(ref dups, batchResult.Duplicates);

                    double fb2Ratio = batchResult.FB2Count > 0 ? (double)batchResult.FB2Count / (batchResult.FB2Count + batchResult.EPUBCount) : 0.5;
                    int fb2ToSubtract = (int)(booksToSubtract * fb2Ratio);
                    int epubToSubtract = booksToSubtract - fb2ToSubtract;

                    fb2Count = Math.Max(0, fb2Count - fb2ToSubtract);
                    epubCount = Math.Max(0, epubCount - epubToSubtract);

                    Log.WriteLine("Batch flush completed: {0} processed, {1} added, {2} duplicates, {3} errors",
                        batchResult.TotalProcessed, batchResult.Added, batchResult.Duplicates, batchResult.Errors);
                }
                else
                {
                    Log.WriteLine("Batch flush completed: {0} books successfully added", batchResult.Added);
                }
            }
            catch (Exception ex)
            {
                Log.WriteLine(LogLevel.Error, "Error flushing books batch: {0}", ex.Message);

                foreach (var book in booksToProcess)
                {
                    try
                    {
                        if (!Library.Add(book))
                        {
                            System.Threading.Interlocked.Increment(ref dups);
                            if (book.BookType == BookType.FB2) fb2Count = Math.Max(0, fb2Count - 1);
                            else epubCount = Math.Max(0, epubCount - 1);
                        }
                    }
                    catch (Exception ex2)
                    {
                        Log.WriteLine(LogLevel.Error, "Error adding book {0}: {1}", book.FileName, ex2.Message);
                    }
                }
            }
        }

        private async Task FlushRemainingBooksAsync()
        {
            List<Book> remaining = null;
            BlockingCollection<List<Book>> queueToFinish = null;
            Task writerToWait = null;

            lock (batchLock)
            {
                if (pendingBooks.Count > 0)
                {
                    Log.WriteLine("Flushing {0} remaining books at scan completion", pendingBooks.Count);
                    remaining = new List<Book>(pendingBooks);
                    pendingBooks.Clear();
                }
                queueToFinish = batchQueue;
                writerToWait = batchWriterTask;
                batchQueue = null;
                batchWriterTask = null;
            }

            if (queueToFinish != null)
            {
                if (remaining != null)
                {
                    try
                    {
                        queueToFinish.Add(remaining);
                        remaining = null;
                    }
                    catch (InvalidOperationException) { }
                }
                queueToFinish.CompleteAdding();
            }

            if (writerToWait != null)
            {
                await writerToWait;
            }

            if (remaining != null && remaining.Count > 0)
            {
                await Task.Run(() => ProcessBooksBatch(remaining));
            }

            try { queueToFinish?.Dispose(); } catch { }

            await Task.Run(() => Library.RefreshCacheAndSave());

            TimeSpan dt = DateTime.Now.Subtract(scanStartTime);
            Log.WriteLine($"Scan completed, elapsed time {dt:hh\\:mm\\:ss}");
        }

        private (int Total, int FB2, int EPUB) GetLibraryStats()
        {
            return (Library.Count, Library.FB2Count, Library.EPUBCount);
        }

        #endregion

        #region Application settings

        private void LoadSettings()
        {
            linkLabel6.Links.Add(0, linkLabel6.Text.Length, "https://github.com/rsarov/SQLiteFTS5NET");

            libraryPath.Text = Settings.Default.LibraryPath;
            if (!string.IsNullOrEmpty(Settings.Default.LibraryPath))
            {
                databaseFileName.Text = "books.sqlite";
            }

            serverName.Validated -= ServerName_Validated;
            serverName.Text = Settings.Default.ServerName ?? "Home library";
            serverName.Validated += ServerName_Validated;

            appVersion.Text = "version 1.1.0.1 (@Rid_Streenger)";

            try
            {
                if (appVersion.Parent != null && appVersion.Parent.Controls["linkForkHome"] == null)
                {
                    var parent = appVersion.Parent;

                    var refLabel17 = parent.Controls["label17"] as System.Windows.Forms.Label;
                    var refLabel18 = parent.Controls["label18"] as System.Windows.Forms.Label;
                    var refLink2 = parent.Controls["linkLabel2"] as System.Windows.Forms.LinkLabel;

                    int labelX = refLabel18 != null ? refLabel18.Location.X : 205;
                    int labelWidth = refLabel18 != null ? refLabel18.Width : 365;
                    int linkX = refLink2 != null ? refLink2.Location.X : 580;
                    var font = refLabel18 != null ? refLabel18.Font : appVersion.Font;

                    int baseLicenseY = refLabel18 != null ? refLabel18.Location.Y : 410;
                    int stepY = (refLabel18 != null && refLabel17 != null && refLabel18.Location.Y > refLabel17.Location.Y) 
                                ? (refLabel18.Location.Y - refLabel17.Location.Y) 
                                : 35;

                    int basedOnY = baseLicenseY + stepY;
                    int forkY = baseLicenseY + (stepY * 2);
                    int docY = baseLicenseY + (stepY * 3);
                    int thanksY = baseLicenseY + (stepY * 4);

                    // Основан на (TinyOPDS upstream)
                    var lblBasedOn = new System.Windows.Forms.Label
                    {
                        Name = "lblBasedOnTitle",
                        Text = "Основан на:",
                        Font = font,
                        Location = new System.Drawing.Point(labelX, basedOnY),
                        Size = new System.Drawing.Size(labelWidth, refLabel18 != null ? refLabel18.Height : 31),
                        TextAlign = System.Drawing.ContentAlignment.TopRight
                    };
                    var linkBasedOn = new System.Windows.Forms.LinkLabel
                    {
                        Name = "linkBasedOnHome",
                        Text = "TinyOPDS — SeNSSoFT (sensboston): https://github.com/sensboston/tinyopds (MIT)",
                        Font = font,
                        AutoSize = true,
                        Location = new System.Drawing.Point(linkX, basedOnY)
                    };
                    linkBasedOn.LinkClicked += (snd, ea) =>
                    {
                        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo { FileName = "https://github.com/sensboston/tinyopds", UseShellExecute = true }); } catch { }
                    };

                    // Fork repository
                    var lblFork = new System.Windows.Forms.Label
                    {
                        Name = "lblForkTitle",
                        Text = "Fork repository:",
                        Font = font,
                        Location = new System.Drawing.Point(labelX, forkY),
                        Size = new System.Drawing.Size(labelWidth, refLabel18 != null ? refLabel18.Height : 31),
                        TextAlign = System.Drawing.ContentAlignment.TopRight
                    };
                    var linkFork = new System.Windows.Forms.LinkLabel
                    {
                        Name = "linkForkHome",
                        Text = "https://github.com/Streenger/tinyopds",
                        Font = font,
                        AutoSize = true,
                        Location = new System.Drawing.Point(linkX, forkY)
                    };
                    linkFork.LinkClicked += (snd, ea) =>
                    {
                        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo { FileName = "https://github.com/Streenger/tinyopds", UseShellExecute = true }); } catch { }
                    };

                    // Documentation + Кнопка Readme
                    var lblDoc = new System.Windows.Forms.Label
                    {
                        Name = "lblDocTitle",
                        Text = "Documentation:",
                        Font = font,
                        Location = new System.Drawing.Point(labelX, docY),
                        Size = new System.Drawing.Size(labelWidth, refLabel18 != null ? refLabel18.Height : 31),
                        TextAlign = System.Drawing.ContentAlignment.TopRight
                    };
                    var btnReadme = new System.Windows.Forms.Button
                    {
                        Name = "btnOpenReadme",
                        Text = "Readme",
                        Font = font,
                        AutoSize = true,
                        Cursor = System.Windows.Forms.Cursors.Hand,
                        Location = new System.Drawing.Point(linkX, docY - 2),
                        Height = (refLabel18 != null ? refLabel18.Height : 24)
                    };
                    btnReadme.Click += (sndBtn, eaBtn) =>
                    {
                        try
                        {
                            string appDir = System.IO.Path.GetDirectoryName(System.Reflection.Assembly.GetExecutingAssembly().Location);
                            string readmePath = System.IO.Path.Combine(appDir, "README.txt");
                            if (!System.IO.File.Exists(readmePath)) readmePath = System.IO.Path.Combine(appDir, "README.md");
                            if (!System.IO.File.Exists(readmePath)) readmePath = System.IO.Path.Combine(appDir, "RELEASE_NOTES_3.17.md");

                            if (System.IO.File.Exists(readmePath))
                            {
                                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo { FileName = readmePath, UseShellExecute = true });
                            }
                            else
                            {
                                var res = System.Windows.Forms.MessageBox.Show(
                                    "Локальный файл README.txt не найден.\nОткрыть страницу на GitHub?",
                                    "Readme",
                                    System.Windows.Forms.MessageBoxButtons.YesNo,
                                    System.Windows.Forms.MessageBoxIcon.Information);

                                if (res == System.Windows.Forms.DialogResult.Yes)
                                {
                                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo { FileName = "https://github.com/Streenger/fatcat/blob/main/README.md", UseShellExecute = true });
                                }
                            }
                        }
                        catch { }
                    };

                    // Сдвиг блока Special thanks
                    var lblThanks = parent.Controls["label20"];
                    var linkThanks = parent.Controls["linkLabel6"];
                    if (lblThanks != null) lblThanks.Location = new System.Drawing.Point(lblThanks.Location.X, thanksY);
                    if (linkThanks != null) linkThanks.Location = new System.Drawing.Point(linkThanks.Location.X, thanksY);

                    parent.Controls.Add(lblBasedOn);
                    parent.Controls.Add(linkBasedOn);
                    parent.Controls.Add(lblFork);
                    parent.Controls.Add(linkFork);
                    parent.Controls.Add(lblDoc);
                    parent.Controls.Add(btnReadme);
                }
            }
            catch { }
            filterByLanguage.Checked = Settings.Default.FilterBooksByInterfaceLanguage;
            oneInstance.Checked = Settings.Default.OnlyOneInstance;
            darkTheme.Checked = Settings.Default.DarkThemeOnWeb;

            if (Utils.IsLinux) startWithWindows.Enabled = false;

            interfaceCombo.SelectedIndex = ClampComboIndex(interfaceCombo, Settings.Default.LocalInterfaceIndex);
            logVerbosity.SelectedIndex = ClampComboIndex(logVerbosity, Settings.Default.LogLevel);
            updateCombo.SelectedIndex = ClampComboIndex(updateCombo, Settings.Default.UpdatesCheck);
            langCombo.SelectedValue = Settings.Default.Language;
            sortOrderCombo.SelectedIndex = Settings.Default.SortOrder;
            newBooksPeriodCombo.SelectedIndex = Settings.Default.NewBooksPeriod;

            label22.Enabled = logVerbosity.Enabled = saveLog.Checked = Settings.Default.SaveLogToDisk;

            openPort.Checked = Settings.Default.UseUPnP && Settings.Default.OpenNATPort;
            banClients.Enabled = rememberClients.Enabled = dataGridView1.Enabled = label24.Enabled = Settings.Default.UseHTTPAuth;
            wrongAttemptsCount.Enabled = banClients.Checked && useHTTPAuth.Checked;

            notifyIcon.Visible = Settings.Default.CloseToTray;
            // updateCheckerTimer intentionally not started (auto-updates disabled)

            if (Settings.Default.BatchSize <= 0)
            {
                Settings.Default.BatchSize = 500;
                Settings.Default.Save();
            }

            radioButton1.Checked = Settings.Default.CacheImagesInMemory;
            radioButton2.Checked = !radioButton1.Checked;
            comboBox1.Text = $"{Settings.Default.MaxRAMImageCacheSizeMB} MB";
            comboBox1.Enabled = radioButton1.Checked;

            try
            {
                HttpProcessor.Credentials.Clear();
                if (!string.IsNullOrEmpty(Settings.Default.Credentials))
                {
                    string decryptedCredentials = Crypt.DecryptStringAES(Settings.Default.Credentials, urlTemplate);
                    if (!string.IsNullOrEmpty(decryptedCredentials))
                    {
                        string[] pairs = decryptedCredentials.Split(';');
                        foreach (string pair in pairs)
                        {
                            if (!string.IsNullOrEmpty(pair))
                            {
                                string[] cred = pair.Split(':');
                                if (cred.Length == 2 && !string.IsNullOrEmpty(cred[0]))
                                {
                                    HttpProcessor.Credentials.Add(new Credential(cred[0], cred[1]));
                                }
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Log.WriteLine(LogLevel.Warning, "Error loading credentials: {0}", ex.Message);
                Settings.Default.Credentials = string.Empty;
                Settings.Default.Save();
            }
        }

        private void SaveSettings()
        {
            Settings.Default.LibraryPath = libraryPath.Text.SanitizePathName();
            Settings.Default.Language = langCombo.SelectedValue as string;
            Settings.Default.Save();
        }

        #endregion

        #region Credentials handling

        private void DataGridView1_CellFormatting(object sender, DataGridViewCellFormattingEventArgs e)
        {
            if (dataGridView1.Columns[e.ColumnIndex].Name == "Password" && e.Value != null)
            {
                dataGridView1.Rows[e.RowIndex].Tag = e.Value;
                e.Value = new string('*', e.Value.ToString().Length);
            }
        }

        void Bs_AddingNew(object sender, AddingNewEventArgs e)
        {
            e.NewObject = new Credential("", "");
        }

        void Bs_CurrentItemChanged(object sender, EventArgs e)
        {
            string s = string.Empty;
            foreach (Credential cred in HttpProcessor.Credentials) s += cred.User + ":" + cred.Password + ";";
            try
            {
                Settings.Default.Credentials = string.IsNullOrEmpty(s) ? string.Empty : Crypt.EncryptStringAES(s, urlTemplate);
            }
            finally
            {
                Settings.Default.Save();
            }
        }

        #endregion

        #region Library scanning support

        private void LibraryPath_TextChanged(object sender, EventArgs e)
        {
            databaseFileName.Text = "books.sqlite";
        }

        private void LibraryPath_Validated(object sender, EventArgs e)
        {
            if (!string.IsNullOrEmpty(databaseFileName.Text) && !Library.LibraryPath.Equals(databaseFileName.Text.SanitizePathName()) &&
                Directory.Exists(libraryPath.Text.SanitizePathName()))
            {
                Library.LibraryPath = Settings.Default.LibraryPath = libraryPath.Text.SanitizePathName();

                var (Total, FB2, EPUB) = GetLibraryStats();
                booksInDB.Text = $"{Total}           fb2: {FB2}       epub: {EPUB}";

                databaseFileName.Text = "books.sqlite";

                watcher.IsEnabled = false;

                Library.Load();
            }
            else
            {
                if (!string.IsNullOrEmpty(Settings.Default.LibraryPath)) libraryPath.Text = Settings.Default.LibraryPath.SanitizePathName();
                else libraryPath.Undo();
            }
        }

        private void FolderButton_Click(object sender, EventArgs e)
        {
            using (FolderBrowserDialog dialog = new FolderBrowserDialog())
            {
                dialog.SelectedPath = libraryPath.Text;
                if (dialog.ShowDialog() == DialogResult.OK)
                {
                    libraryPath.Text = dialog.SelectedPath.SanitizePathName();
                    LibraryPath_Validated(sender, e);
                }
            }
        }

        private async void ScannerButton_Click(object sender, EventArgs e)
        {
            if (scanner.Status != FileScannerStatus.SCANNING)
            {
                if (Settings.Default.NormalizeLibrary) NormalizationCollector.Reset();

                AttachScannerHandlers();

                if (Settings.Default.ClearDBOnScan)
                {
                    try
                    {
                        scannerButton.Text = Localizer.Text("Cleaning database...");
                        scannerButton.Enabled = false;

                        Library.ClearDatabase(preserveGenres: true);
                        Log.WriteLine("Database cleared before scanning (CleanDBOnScan = true)");
                        var stats = GetLibraryStats();
                        stats.Total = stats.FB2 = stats.EPUB = 0;
                        booksInDB.Text = $"{stats.Total}           fb2: {stats.FB2}       epub: {stats.EPUB}";
                    }
                    catch (Exception ex)
                    {
                        Log.WriteLine(LogLevel.Error, "Failed to clear database before scan: {0}", ex.Message);
                    }
                    finally
                    {
                        scannerButton.Enabled = true;
                    }
                }

                fb2Count = epubCount = skippedFiles = invalidFiles = dups = 0;
                scanStartTime = DateTime.Now;
                startTime.Text = scanStartTime.ToString(@"HH\:mm\:ss");
                // --- Структурная нормализация библиотеки ДО индексации ---
                if (Settings.Default.NormalizeLibrary)
                {
                    // Пауза наблюдателя: Normalize сам создаёт .zip и удаляет .fb2/.epub.
                    // Если watcher включён, он среагирует на ПРАВКИ САМОГО нормализатора → гонка.
                    bool watcherWasEnabled = watcher != null && watcher.IsEnabled;
                    if (watcherWasEnabled) watcher.IsEnabled = false;

                    scannerButton.Enabled = false;
                    LibraryNormalizer.IsRunning = true;
                    status.Text = Localizer.Text("Нормализация архивов");

                    string normPath = libraryPath.Text.SanitizePathName();
                    try
                    {
                        var normResult = await Task.Run(() =>
                            LibraryNormalizer.Normalize(normPath, Settings.Default.KeepOriginals));

                        Log.WriteLine("LibraryNormalizer: split={0}, extracted={1}, packed={2}, errors={3}",
                            normResult.ArchivesSplit, normResult.BooksExtracted,
                            normResult.BooksPacked, normResult.Errors);
                    }
                    finally
                    {
                        LibraryNormalizer.IsRunning = false;
                        scannerButton.Enabled = true;
                    }
                    // Возвращаем watcher в прежнее состояние. Файлы, созданные во время паузы,
                    // не «переиграются» — их подхватит полный скан ниже.
                    if (watcherWasEnabled) watcher.IsEnabled = true;
                }
                // Имена известных файлов - в память: проверка пропуска без SQL на каждый файл
                scannerButton.Enabled = false;
                try { await Task.Run(() => Library.PreloadKnownFiles()); }
                finally { scannerButton.Enabled = true; }

                ScanProfile.Reset();
                EnsureBatchWriterStarted();
                scanner.Start(libraryPath.Text.SanitizePathName());
                scannerButton.Text = Localizer.Text("Stop scanning");

                Log.WriteLine("Directory scanner started with batch size: {0}", Settings.Default.BatchSize);
            }
            else
            {
                batchStopRequested = true;
                scanner.Stop();
                Library.ReleaseKnownFiles();
                _ = Task.Run(async () =>
                {
                    await FlushRemainingBooksAsync();
                    Log.WriteLine(ScanProfile.Summary());
                    Log.WriteLine(ScanProfile.SummaryFb2());
                    BeginInvoke((MethodInvoker)delegate
                    {
                        UpdateInfo(true);
                        scannerButton.Text = Localizer.Text("Start scanning");
                        Log.WriteLine("Directory scanner stopped");
                    });
                });
            }
        }
        /// <summary>
        /// Идемпотентная подписка на события сканера.
        /// Каждый -= гасит возможную предыдущую подписку, поэтому
        /// повторные нажатия кнопки не размножают обработчики.
        /// </summary>
        private void AttachScannerHandlers()
        {
            scanner.OnBookFound -= Scanner_OnBookFound;
            scanner.OnInvalidBook -= Scanner_OnInvalidBook;
            scanner.OnFileSkipped -= Scanner_OnFileSkipped;
            scanner.OnScanCompleted -= Scanner_OnScanCompleted;

            scanner.OnBookFound += Scanner_OnBookFound;
            scanner.OnInvalidBook += Scanner_OnInvalidBook;
            scanner.OnFileSkipped += Scanner_OnFileSkipped;
            scanner.OnScanCompleted += Scanner_OnScanCompleted;
        }

        private void Scanner_OnInvalidBook(object sender, InvalidBookEventArgs e)
        {
            invalidFiles++;
            if (Settings.Default.NormalizeLibrary) NormalizationCollector.AddBad(e.BookName);
        }

        private DateTime lastSkipUiUpdate = DateTime.MinValue;

        private void Scanner_OnFileSkipped(object sender, FileSkippedEventArgs e)
        {
            skippedFiles = e.Count;

            // Не чаще 4 раз в секунду: обновление интерфейса на каждый пропущенный файл
            // (их сотни тысяч) только замедляет сканирование
            var now = DateTime.UtcNow;
            if ((now - lastSkipUiUpdate).TotalMilliseconds < 250) return;
            lastSkipUiUpdate = now;
            UpdateInfo();
        }

        private async void Scanner_OnScanCompleted(object sender, EventArgs e)
        {
            await FlushRemainingBooksAsync();

            if (Settings.Default.NormalizeLibrary)
            {
                var mv = NormalizationCollector.MoveAll(Library.LibraryPath);
                Log.WriteLine("Normalization: moved bad={0}, dup={1}", mv.BadMoved, mv.DupMoved);
            }

            Library.ReleaseKnownFiles();
            Log.WriteLine(ScanProfile.Summary());
            Log.WriteLine(ScanProfile.SummaryFb2());

            UpdateInfo(true);
            Log.WriteLine("Directory scanner completed");
        }
        void Scanner_OnBookFound(object sender, BookFoundEventArgs e)
        {
            AddBookToBatch(e.Book);

            if (e.Book.BookType == BookType.FB2) fb2Count++;
            else epubCount++;

            var now = DateTime.UtcNow;
            if ((now - lastBookUiUpdate).TotalMilliseconds < 250) return;
            lastBookUiUpdate = now;
            UpdateInfo();
        }

        private void UpdateInfo(bool IsScanFinished = false)
        {
            if (InvokeRequired) { BeginInvoke((MethodInvoker)delegate { InternalUpdateInfo(IsScanFinished); }); }
            else { InternalUpdateInfo(IsScanFinished); }
        }

        private void InternalUpdateInfo(bool IsScanFinished)
        {
            long tUi = System.Diagnostics.Stopwatch.GetTimestamp();
            System.Threading.Interlocked.Increment(ref ScanProfile.UiCalls);
            try { InternalUpdateInfoCore(IsScanFinished); }
            finally { System.Threading.Interlocked.Add(ref ScanProfile.UiTicks, System.Diagnostics.Stopwatch.GetTimestamp() - tUi); }
        }

        private void InternalUpdateInfoCore(bool IsScanFinished)
        {
            var (Total, FB2, EPUB) = GetLibraryStats();
            if (Total > 0) booksInDB.Text = $"{Total}           fb2: {FB2}       epub: {EPUB}";
            booksFound.Text = $"fb2: {fb2Count}   epub: {epubCount}";
            skippedBooks.Text = skippedFiles.ToString();
            invalidBooks.Text = invalidFiles.ToString();
            duplicates.Text = dups.ToString();
            int totalProcessed = fb2Count + epubCount + skippedFiles + invalidFiles + dups;
            booksProcessed.Text = totalProcessed.ToString();

            TimeSpan dt = DateTime.Now.Subtract(scanStartTime);
            elapsedTime.Text = dt.ToString(@"hh\:mm\:ss");
            rate.Text = (dt.TotalSeconds) > 0 ? string.Format(Localizer.Text("{0} books/min"), (int)(totalProcessed / dt.TotalSeconds * 60)) : "---";
            if (scannerButton.Enabled)
            {
                if (LibraryNormalizer.IsRunning)
            {
                status.Text = Localizer.Text("Нормализация архивов");
            }
            else
            {
                status.Text = IsScanFinished ? Localizer.Text("FINISHED") : (scanner.Status == FileScannerStatus.SCANNING ? Localizer.Text("SCANNING") : Localizer.Text("STOPPED"));
            }
                scannerButton.Text = (scanner.Status == FileScannerStatus.SCANNING) ? Localizer.Text("Stop scanning") : Localizer.Text("Start scanning");
            }
        }

        #endregion

        #region HTTP (OPDS) server & network support

        private void ServerButton_Click(object sender, EventArgs e)
        {
            if (server == null) StartHttpServer(); else StopHttpServer();
        }

        private void StartHttpServer()
        {
            HttpProcessor.ClearAllAuthorizedClients();
            server = new OPDSServer(IPAddress.Any, int.Parse(Settings.Default.ServerPort));

            serverThread = new Thread(new ThreadStart(server.Listen)) { Priority = ThreadPriority.BelowNormal };
            serverThread.Start();
            server.ServerReady.WaitOne(TimeSpan.FromMilliseconds(500));
            if (!server.IsActive)
            {
                if (server.ServerException != null)
                {
                    if (server.ServerException is System.Net.Sockets.SocketException)
                    {
                        MessageBox.Show(string.Format(Localizer.Text("Probably, port {0} is already in use. Please try different port value."), Settings.Default.ServerPort), Localizer.Text("Warning"), MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    }
                    else
                    {
                        MessageBox.Show(server.ServerException.Message, Localizer.Text("Error"), MessageBoxButtons.OK, MessageBoxIcon.Error);
                    }
                    server.StopServer();
                    serverThread = null;
                    server = null;
                }
            }
            else
            {
                serverButton.Text = serverMenuItem.Text = Localizer.Text("Stop server");
                Log.WriteLine("HTTP server started");
                if (Settings.Default.HttpsEnabled)
                {
                    string httpsErr;
                    if (!StartSelectedHttps(out httpsErr))
                        Log.WriteLine(LogLevel.Warning, "HTTPS auto-start failed: {0}", httpsErr);
                    UpdateHttpsStatus();
                }
            }
        }

        private void StopHttpServer()
        {
            StopAllHttps();
            if (server != null)
            {
                server.StopServer();
                serverThread = null;
                server = null;
                Log.WriteLine("HTTP server stopped");
            }
            serverButton.Text = serverMenuItem.Text = Localizer.Text("Start server");
        }

        private void RestartHttpServer()
        {
            StopHttpServer();
            StartHttpServer();
        }

        private void UseUPnP_CheckStateChanged(object sender, EventArgs e)
        {
            upnpController.DiscoverAsync(true);
        }

        private void OpenPort_CheckedChanged(object sender, EventArgs e)
        {
            if (upnpController != null && upnpController.UPnPReady)
            {
                int port = int.Parse(Settings.Default.ServerPort);
                if (openPort.Checked)
                {
                    upnpController.ForwardPort(port, System.Net.Sockets.ProtocolType.Tcp, "FatCatOPDS server");
                    Log.WriteLine("Port {0} forwarded by UPnP", port);
                }
                else
                {
                    upnpController.DeleteForwardingRule(port, System.Net.Sockets.ProtocolType.Tcp);
                    Log.WriteLine("Port {0} closed", port);
                }
            }
        }

        private static int ClampComboIndex(ComboBox combo, int index)
        {
            int max = (combo != null && combo.Items != null) ? combo.Items.Count - 1 : -1;
            if (max < 0) return -1;
            return Math.Max(0, Math.Min(max, index));
        }

        private static void BindSafeSelectedIndex(ComboBox combo, string settingName, Action<int> setter)
        {
            var prop = Settings.Default.GetType().GetProperty(settingName);
            if (prop != null && prop.PropertyType == typeof(int))
            {
                int current = (int)prop.GetValue(Settings.Default, null);
                int clamped = ClampComboIndex(combo, current);
                if (clamped != current) setter(clamped);
            }
            var binding = new Binding("SelectedIndex", Settings.Default, settingName, false, DataSourceUpdateMode.OnPropertyChanged);
            binding.Format += (s, ev) =>
            {
                int idx = ev.Value is int i ? i : 0;
                ev.Value = ClampComboIndex(combo, idx);
            };
            combo.DataBindings.Add(binding);
        }

        private void InterfaceCombo_SelectedIndexChanged(object sender, EventArgs e)
        {
            if (interfaceCombo.SelectedIndex < 0) return;
            if (upnpController != null && upnpController.InterfaceIndex != interfaceCombo.SelectedIndex)
            {
                upnpController.InterfaceIndex = interfaceCombo.SelectedIndex;
                intLink.Text = string.Format(urlTemplate, upnpController.LocalIP.ToString(), Settings.Default.ServerPort, rootPrefix.Text);
                intWebLink.Text = string.Format(urlTemplate, upnpController.LocalIP.ToString(), Settings.Default.ServerPort, string.Empty);

                if (Settings.Default.UseUPnP && openPort.Checked)
                {
                    int port = int.Parse(Settings.Default.ServerPort);
                    upnpController.DeleteForwardingRule(port, System.Net.Sockets.ProtocolType.Tcp);
                    upnpController.ForwardPort(port, System.Net.Sockets.ProtocolType.Tcp, "FatCatOPDS server");
                }
                RestartHttpServer();
            }
        }

        #endregion

        #region Form minimizing and closing

        // Last size/location of the visible window that fitted the screen
        private Size normalSize = Size.Empty;
        private Point normalLocation;

        private void ConfigureAdaptiveLayout(float dpiScale)
        {
            SuspendLayout();
            try
            {
                if (FormBorderStyle != FormBorderStyle.Sizable)
                    FormBorderStyle = FormBorderStyle.Sizable;
                if (!MaximizeBox)
                    MaximizeBox = true;

                tabControl1.Dock = DockStyle.Fill;
                tabControl1.Location = Point.Empty;
                tabControl1.SizeMode = TabSizeMode.Normal;
                tabControl1.Multiline = false;
                tabControl1.Padding = new Point(Math.Max(6, (int)(6 * dpiScale)), Math.Max(3, (int)(3 * dpiScale)));

                foreach (TabPage page in tabControl1.TabPages)
                    page.AutoScroll = true;

                Rectangle area = Screen.FromControl(this).WorkingArea;
                int minW = Math.Min((int)(620 * dpiScale), Math.Max(560, area.Width - 20));
                int minH = Math.Min((int)(430 * dpiScale), Math.Max(400, area.Height - 20));
                MinimumSize = new Size(minW, minH);

                int targetW = Math.Max(ClientSize.Width, (int)(660 * dpiScale));
                int targetH = Math.Max(ClientSize.Height, (int)(465 * dpiScale));
                int maxClientW = Math.Max(minW, (int)(area.Width * 0.92));
                int maxClientH = Math.Max(minH, (int)(area.Height * 0.92));
                ClientSize = new Size(Math.Min(targetW, maxClientW), Math.Min(targetH, maxClientH));

                // tabPage7 is OPDS routes (treeViewOPDS); tabPage4 is About
                tabPage4.Padding = new Padding(0);
                tabPage7.Padding = new Padding(8);
                treeViewOPDS.Dock = DockStyle.Fill;

                // tabPage5 is Authorization: anchor Top|Left and size explicitly in LayoutAuthTab()
                dataGridView1.BackgroundColor = SystemColors.Window;
                dataGridView1.Anchor = AnchorStyles.Top | AnchorStyles.Left;
                clearAuthorizedClients.Anchor = AnchorStyles.Top | AnchorStyles.Left;
                banClients.Anchor = wrongAttemptsCount.Anchor = label24.Anchor = AnchorStyles.Top | AnchorStyles.Left;
                label28.Anchor = statGoodLogins.Anchor = label30.Anchor = statWrongLogins.Anchor =
                    label31.Anchor = statBannedClients.Anchor = labelFirewallBlocked.Anchor = statFirewallBlocked.Anchor =
                    AnchorStyles.Top | AnchorStyles.Left;
                tabPage5.Resize -= TabPageAuth_Resize;
                tabPage5.Resize += TabPageAuth_Resize;

                // Keep Security tab controls Top|Left anchored and size them explicitly in LayoutSecurityTab()
                // to avoid WinForms collapsing Designer-wide (1620px) GroupBoxes to ~1px on unrealized tabs.
                groupBoxHttps.Anchor = AnchorStyles.Top | AnchorStyles.Left;
                httpsSniNoteLabel.Anchor = AnchorStyles.Top | AnchorStyles.Left;
                httpsCertInfoLabel.Anchor = AnchorStyles.Top | AnchorStyles.Left;
                groupBoxFirewall.Anchor = AnchorStyles.Top | AnchorStyles.Left;
                firewallStatusLabel.Anchor = AnchorStyles.Top | AnchorStyles.Left;
                firewallIpInput.Anchor = AnchorStyles.Top | AnchorStyles.Left;
                httpsPortsReminderLabel.Anchor = AnchorStyles.Top | AnchorStyles.Left;

                tabPageSecurity.Resize -= TabPageSecurity_Resize;
                tabPageSecurity.Resize += TabPageSecurity_Resize;
                tabControl1.SelectedIndexChanged -= TabControl1_LayoutRefresh;
                tabControl1.SelectedIndexChanged += TabControl1_LayoutRefresh;
            }
            finally
            {
                ResumeLayout(true);
            }
        }

        private void KeepNormalBounds()
        {
            if (normalSize.IsEmpty || WindowState != FormWindowState.Normal) return;

            Rectangle area = Screen.FromControl(this).WorkingArea;
            if (area.Contains(Bounds)) return;

            int w = Math.Min(Width, area.Width);
            int h = Math.Min(Height, area.Height);
            int x = Math.Max(area.Left, Math.Min(Left, area.Right - w));
            int y = Math.Max(area.Top, Math.Min(Top, area.Bottom - h));
            Bounds = new Rectangle(x, y, w, h);
        }

        private void MainForm_Move(object sender, EventArgs e)
        {
            if (Visible && WindowState == FormWindowState.Normal &&
                Screen.FromControl(this).WorkingArea.Contains(Bounds))
            {
                normalLocation = Location;
                normalSize = Size;
            }
        }

        private void MainForm_Resize(object sender, EventArgs e)
        {
            KeepNormalBounds();
            if (Visible && WindowState == FormWindowState.Normal &&
                Screen.FromControl(this).WorkingArea.Contains(Bounds))
            {
                normalSize = Size;
            }

            if (Settings.Default.CloseToTray)
            {
                if (WindowState == FormWindowState.Minimized)
                {
                    Visible = false;
                    notifyIcon.Visible = true;
                    windowMenuItem.Text = Localizer.Text("Show window");
                }
                // Windows sends WM_SIZE to hidden windows too (display reconfiguration, TV standby,
                // remote desktop virtual screen), so a resize must never show a window hidden to tray
                else if (WindowState == FormWindowState.Normal && Visible)
                {
                    notifyIcon.Visible = true;
                    windowMenuItem.Text = Localizer.Text("Hide window");
                }
            }
        }

        private void WindowMenuItem_Click(object sender, EventArgs e)
        {
            if (Visible && ShowInTaskbar)
            {
                Visible = false;
                if (Settings.Default.CloseToTray) notifyIcon.Visible = true;
                windowMenuItem.Text = Localizer.Text("Show window");
            }
            else ShowMainWindow();
        }

        // The window may be visible but covered by other windows, so a click on the tray icon
        // always shows it on top instead of toggling it
        private void ShowMainWindow()
        {
            if (!ShowInTaskbar)
            {
                ShowInTaskbar = true;
                notifyIcon.Visible = Settings.Default.CloseToTray;
            }
            Visible = true;
            WindowState = FormWindowState.Normal;
            KeepNormalBounds();
            // When the tray overflow area closes after the click, Windows activates the previous
            // window again, so the form is brought to the top once more a moment later
            BringToTop();
            var timer = new System.Windows.Forms.Timer { Interval = 300 };
            timer.Tick += (_, __) => { timer.Dispose(); BringToTop(); };
            timer.Start();
            windowMenuItem.Text = Localizer.Text("Hide window");
        }

        // Windows may refuse to give the focus (foreground lock), but the z-order can be
        // changed, so the window is put on top of the others even when it is not activated
        private void BringToTop()
        {
            if (!Visible) return;
            TopMost = true;
            TopMost = false;
            Activate();
        }

        private void NotifyIcon1_MouseClick(object sender, MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left) return;
            // the click hides the window only when it is really seen, a covered window is brought to the top
            if (Visible && ShowInTaskbar && WindowState == FormWindowState.Normal && !IsCovered())
                WindowMenuItem_Click(this, null);
            else
                ShowMainWindow();
        }

        [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr hWnd, uint uCmd);
        [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr hWnd);
        [DllImport("user32.dll")] static extern bool IsIconic(IntPtr hWnd);
        [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr hWnd, int nIndex);
        [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);
        [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr hWnd, int attribute, out int value, int size);
        [StructLayout(LayoutKind.Sequential)] struct RECT { public int Left, Top, Right, Bottom; }

        // Is any normal window of another application above the form and overlapping it?
        // Topmost windows (tray, remote desktop toolbars), tool windows and cloaked UWP windows are ignored
        private bool IsCovered()
        {
            if (Utils.IsLinux) return false;
            try
            {
                const uint GW_HWNDPREV = 3;
                const int GWL_EXSTYLE = -20, WS_EX_TOPMOST = 0x8, WS_EX_TOOLWINDOW = 0x80, DWMWA_CLOAKED = 14;

                GetWindowRect(Handle, out RECT r);
                var form = Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom);
                uint ownPid = (uint)Process.GetCurrentProcess().Id;

                for (IntPtr h = GetWindow(Handle, GW_HWNDPREV); h != IntPtr.Zero; h = GetWindow(h, GW_HWNDPREV))
                {
                    if (!IsWindowVisible(h) || IsIconic(h)) continue;
                    if ((GetWindowLong(h, GWL_EXSTYLE) & (WS_EX_TOPMOST | WS_EX_TOOLWINDOW)) != 0) continue;
                    if (DwmGetWindowAttribute(h, DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0) continue;
                    GetWindowThreadProcessId(h, out uint pid);
                    if (pid == ownPid) continue;
                    GetWindowRect(h, out r);
                    if (form.IntersectsWith(Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom))) return true;
                }
            }
            catch { }
            return false;
        }

        private bool realExit = false;
        private void MainForm_FormClosing(object sender, FormClosingEventArgs e)
        {
            if (Settings.Default.CloseToTray && !realExit)
            {
                e.Cancel = true;
                Visible = false;
                WindowState = FormWindowState.Minimized;
                windowMenuItem.Text = Localizer.Text("Show window");
            }
        }

        private void MainForm_FormClosed(object sender, FormClosedEventArgs e)
        {
            SaveSettings();

            if (updateChecker != null && updateChecker.IsChecking)
            {
                updateChecker.Cancel();
            }

            if (server != null && server.IsActive)
            {
                server.StopServer();
                serverThread = null;
                server = null;

                if (upnpController != null)
                {
                    if (Settings.Default.UseUPnP)
                    {
                        int port = int.Parse(Settings.Default.ServerPort);
                        upnpController.DeleteForwardingRule(port, System.Net.Sockets.ProtocolType.Tcp);
                    }
                    upnpController.DiscoverCompleted -= UpnpController_DiscoverCompleted;
                    upnpController.Dispose();
                }
            }

            if (scanner.Status == FileScannerStatus.SCANNING) scanner.Stop();
            StopAllHttps();

            notifyIcon.Visible = false;

            Log.WriteLine("FatCatOPDS closed\n");
        }

        private void ExitMenuItem_Click(object sender, EventArgs e)
        {
            realExit = true;
            Close();
        }

        #endregion

        #region Form controls handling

        private void OneInstance_CheckedChanged(object sender, EventArgs e)
        {
            if (sender != null)
            {
                Settings.Default.OnlyOneInstance = oneInstance.Checked;
                Settings.Default.Save();
            }
        }

        private void CacheType_CheckedChanged(object sender, EventArgs e)
        {
            if (sender != null)
            {
                comboBox1.Enabled = (sender == radioButton1);
                Settings.Default.CacheImagesInMemory = (sender == radioButton1);
                Settings.Default.Save();
            }
        }

        private void ComboBox1_SelectedIndexChanged(object sender, EventArgs e)
        {
            if (sender != null)
            {
                var data = ((sender as ComboBox).SelectedItem as string).Split();
                if (int.TryParse(data[0], out int memorySize))
                {
                    Settings.Default.MaxRAMImageCacheSizeMB = memorySize;
                    Settings.Default.Save();
                }
            }
        }

        private void UseWatcher_CheckedChanged(object sender, EventArgs e)
        {
            if (watcher != null && watcher.IsEnabled != useWatcher.Checked)
            {
                watcher.IsEnabled = useWatcher.Checked;
                Settings.Default.WatchLibrary = watcher.IsEnabled;
                Settings.Default.Save();
            }
        }

        private void CloseToTray_CheckedChanged(object sender, EventArgs e)
        {
            notifyIcon.Visible = closeToTray.Checked;

            if (!closeToTray.Checked && !Visible)
            {
                Visible = true;
                WindowState = FormWindowState.Normal;
            }
        }

        private void StartWithWindows_CheckedChanged(object sender, EventArgs e)
        {
            Microsoft.Win32.RegistryKey registryKey = Microsoft.Win32.Registry.CurrentUser.OpenSubKey("SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Run", true);
            bool exists = (registryKey.GetValue("TinyOPDS") != null);
            if (startWithWindows.Checked && !exists) registryKey.SetValue("TinyOPDS", Application.ExecutablePath);
            else if (exists && !startWithWindows.Checked) registryKey.DeleteValue("TinyOPDS");
        }

        private void SaveLog_CheckedChanged(object sender, EventArgs e)
        {
            Log.SaveToFile = label22.Enabled = logVerbosity.Enabled = saveLog.Checked;
        }

        private void UpdateServerLinks()
        {
            if (upnpController != null)
            {
                if (upnpController.LocalIP != null)
                {
                    intLink.Text = string.Format(urlTemplate, upnpController.LocalIP.ToString(), Settings.Default.ServerPort, rootPrefix.Text);
                    intWebLink.Text = string.Format(urlTemplate, upnpController.LocalIP.ToString(), Settings.Default.ServerPort, string.Empty);
                }
                if (upnpController.ExternalIP != null)
                {
                    extLink.Text = string.Format(urlTemplate, upnpController.ExternalIP.ToString(), Settings.Default.ServerPort, rootPrefix.Text);
                    extWebLink.Text = string.Format(urlTemplate, upnpController.ExternalIP.ToString(), Settings.Default.ServerPort, string.Empty);
                }
            }
        }

        private void RootPrefix_TextChanged(object sender, EventArgs e)
        {
            if (sender is TextBox && (sender as TextBox).CanUndo)
            {
                if (rootPrefix.Text.EndsWith("/")) rootPrefix.Text = rootPrefix.Text.Remove(rootPrefix.Text.Length - 1);
                UpdateServerLinks();
            }
        }

        private void ServerPort_Validated(object sender, EventArgs e)
        {
            bool valid = int.TryParse(serverPort.Text, out int port);
            if (valid && port >= 1 && port <= 65535)
            {
                if (upnpController != null && upnpController.UPnPReady && openPort.Checked)
                {
                    openPort.Checked = false;
                    Settings.Default.ServerPort = port.ToString();
                    openPort.Checked = true;
                }
                else Settings.Default.ServerPort = port.ToString();
                if (server != null && server.IsActive)
                {
                    RestartHttpServer();
                }
            }
            else
            {
                MessageBox.Show(Localizer.Text("Invalid port value: value must be numeric and in range from 1 to 65535"), Localizer.Text("Warning"), MessageBoxButtons.OK, MessageBoxIcon.Warning);
                serverPort.Text = Settings.Default.ServerPort.ToString();
            }
            UpdateServerLinks();
        }

        private void LangCombo_SelectedValueChanged(object sender, EventArgs e)
        {
            var lang = langCombo.SelectedValue as string;
            Settings.Default.Language = lang;
            Settings.Default.Save();
            Localizer.SetLanguage(this, lang);
            appVersion.Text = "version 1.1.0.1 (@Rid_Streenger)";
            RefreshHttpsModeComboLabels();
            UpdateHttpsStatus();
            UpdateFirewallStatus();
            RefreshCatalogOptionSizes();

            try
            {
                if (appVersion.Parent != null && appVersion.Parent.Controls["linkForkHome"] == null)
                {
                    var parent = appVersion.Parent;

                    var refLabel17 = parent.Controls["label17"] as System.Windows.Forms.Label;
                    var refLabel18 = parent.Controls["label18"] as System.Windows.Forms.Label;
                    var refLink2 = parent.Controls["linkLabel2"] as System.Windows.Forms.LinkLabel;

                    int labelX = refLabel18 != null ? refLabel18.Location.X : 205;
                    int labelWidth = refLabel18 != null ? refLabel18.Width : 365;
                    int linkX = refLink2 != null ? refLink2.Location.X : 580;
                    var font = refLabel18 != null ? refLabel18.Font : appVersion.Font;

                    int baseLicenseY = refLabel18 != null ? refLabel18.Location.Y : 410;
                    int stepY = (refLabel18 != null && refLabel17 != null && refLabel18.Location.Y > refLabel17.Location.Y) 
                                ? (refLabel18.Location.Y - refLabel17.Location.Y) 
                                : 35;

                    int forkY = baseLicenseY + stepY;
                    int docY = baseLicenseY + (stepY * 2);
                    int thanksY = baseLicenseY + (stepY * 3);

                    // Fork repository
                    var lblFork = new System.Windows.Forms.Label
                    {
                        Name = "lblForkTitle",
                        Text = "Fork repository:",
                        Font = font,
                        Location = new System.Drawing.Point(labelX, forkY),
                        Size = new System.Drawing.Size(labelWidth, refLabel18 != null ? refLabel18.Height : 31),
                        TextAlign = System.Drawing.ContentAlignment.TopRight
                    };
                    var linkFork = new System.Windows.Forms.LinkLabel
                    {
                        Name = "linkForkHome",
                        Text = "https://github.com/Streenger/tinyopds",
                        Font = font,
                        AutoSize = true,
                        Location = new System.Drawing.Point(linkX, forkY)
                    };
                    linkFork.LinkClicked += (snd, ea) =>
                    {
                        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo { FileName = "https://github.com/Streenger/tinyopds", UseShellExecute = true }); } catch { }
                    };

                    // Documentation + Кнопка Readme
                    var lblDoc = new System.Windows.Forms.Label
                    {
                        Name = "lblDocTitle",
                        Text = "Documentation:",
                        Font = font,
                        Location = new System.Drawing.Point(labelX, docY),
                        Size = new System.Drawing.Size(labelWidth, refLabel18 != null ? refLabel18.Height : 31),
                        TextAlign = System.Drawing.ContentAlignment.TopRight
                    };
                    var btnReadme = new System.Windows.Forms.Button
                    {
                        Name = "btnOpenReadme",
                        Text = "Readme",
                        Font = font,
                        AutoSize = true,
                        Cursor = System.Windows.Forms.Cursors.Hand,
                        Location = new System.Drawing.Point(linkX, docY - 2),
                        Height = (refLabel18 != null ? refLabel18.Height : 24)
                    };
                    btnReadme.Click += (sndBtn, eaBtn) =>
                    {
                        try
                        {
                            string appDir = System.IO.Path.GetDirectoryName(System.Reflection.Assembly.GetExecutingAssembly().Location);
                            string readmePath = System.IO.Path.Combine(appDir, "README.txt");
                            if (!System.IO.File.Exists(readmePath)) readmePath = System.IO.Path.Combine(appDir, "README.md");
                            if (!System.IO.File.Exists(readmePath)) readmePath = System.IO.Path.Combine(appDir, "RELEASE_NOTES_3.17.md");

                            if (System.IO.File.Exists(readmePath))
                            {
                                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo { FileName = readmePath, UseShellExecute = true });
                            }
                            else
                            {
                                var res = System.Windows.Forms.MessageBox.Show(
                                    "Локальный файл README.txt не найден.\nОткрыть страницу на GitHub?",
                                    "Readme",
                                    System.Windows.Forms.MessageBoxButtons.YesNo,
                                    System.Windows.Forms.MessageBoxIcon.Information);

                                if (res == System.Windows.Forms.DialogResult.Yes)
                                {
                                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo { FileName = "https://github.com/Streenger/fatcat/blob/main/README.md", UseShellExecute = true });
                                }
                            }
                        }
                        catch { }
                    };

                    // Сдвиг блока Special thanks
                    var lblThanks = parent.Controls["label20"];
                    var linkThanks = parent.Controls["linkLabel6"];
                    if (lblThanks != null) lblThanks.Location = new System.Drawing.Point(lblThanks.Location.X, thanksY);
                    if (linkThanks != null) linkThanks.Location = new System.Drawing.Point(linkThanks.Location.X, thanksY);

                    parent.Controls.Add(lblFork);
                    parent.Controls.Add(linkFork);
                    parent.Controls.Add(lblDoc);
                    parent.Controls.Add(btnReadme);
                }
            }
            catch { }
            scannerButton.Text = Localizer.Text((scanner.Status == FileScannerStatus.STOPPED) ? "Start scanning" : "Stop scanning");
            serverButton.Text = Localizer.Text((server == null) ? "Start server" : "Stop server");
            serverMenuItem.Text = Localizer.Text((server == null) ? "Start server" : "Stop server");
            windowMenuItem.Text = Localizer.Text(Visible || ShowInTaskbar ? "Hide window" : "Show window");
            logVerbosity.Items[0] = Localizer.Text("Info, warnings and errors");
            logVerbosity.Items[1] = Localizer.Text("Warnings and errors");
            logVerbosity.Items[2] = Localizer.Text("Errors only");
            updateCombo.Items[0] = Localizer.Text("Never");
            updateCombo.Items[1] = Localizer.Text("Once a week");
            updateCombo.Items[2] = Localizer.Text("Once a month");
            sortOrderCombo.Items[0] = Localizer.Text("Latin first");
            sortOrderCombo.Items[1] = Localizer.Text("Cyrillic first");
            newBooksPeriodCombo.Items[0] = Localizer.Text("one week");
            newBooksPeriodCombo.Items[1] = Localizer.Text("two weeks");
            newBooksPeriodCombo.Items[2] = Localizer.Text("three weeks");
            newBooksPeriodCombo.Items[3] = Localizer.Text("month");
            newBooksPeriodCombo.Items[4] = Localizer.Text("month and half");
            newBooksPeriodCombo.Items[5] = Localizer.Text("two month");
            newBooksPeriodCombo.Items[6] = Localizer.Text("three month");

            if (dataGridView1.Columns.Count >= 2)
            {
                dataGridView1.Columns[0].HeaderText = Localizer.Text("User");
                dataGridView1.Columns[1].HeaderText = Localizer.Text("Password");
            }
            BuildOPDSTree();
        }

        private void DonateButton_Click(object sender, EventArgs e)
        {
            const string business = "sens.boston@gmail.com", description = "Donation%20for%20the%20TinyOPDS", country = "US", currency = "USD";
            string url = string.Format("https://www.paypal.com/cgi-bin/webscr?cmd=_donations&business={0}&lc={1}&item_name={2}&currency_code={3}&bn=PP%2dDonationsBF",
                business, country, description, currency);
            Process.Start(url);
        }

        private bool CheckUrl(string uriName)
        {
            bool result = Uri.TryCreate(uriName, UriKind.Absolute, out Uri uriResult);
            return result && (uriResult.Scheme == Uri.UriSchemeHttp || uriResult.Scheme == Uri.UriSchemeHttps);
        }

        private void LinkLabel_LinkClicked(object sender, LinkLabelLinkClickedEventArgs e)
        {
            if (sender is LinkLabel && CheckUrl((sender as LinkLabel).Text))
            {
                System.Diagnostics.Process.Start((sender as LinkLabel).Text);
            }
        }

        private void LinkLabel3_LinkClicked(object sender, LinkLabelLinkClickedEventArgs e)
        {
            if (sender is LinkLabel && CheckUrl((sender as LinkLabel).Links[0].LinkData as string))
            {
                System.Diagnostics.Process.Start((sender as LinkLabel).Links[0].LinkData as string);
            }
        }

        private void UseHTTPAuth_CheckedChanged(object sender, EventArgs e)
        {
            dataGridView1.Enabled = banClients.Enabled = rememberClients.Enabled = label24.Enabled = useHTTPAuth.Checked;
            wrongAttemptsCount.Enabled = banClients.Enabled && banClients.Checked;
        }

        private void BanClients_CheckedChanged(object sender, EventArgs e)
        {
            wrongAttemptsCount.Enabled = banClients.Checked;
        }

        private void LogVerbosity_SelectedIndexChanged(object sender, EventArgs e)
        {
            Log.VerbosityLevel = (LogLevel)logVerbosity.SelectedIndex;
        }

        private void UpdateCombo_SelectedIndexChanged(object sender, EventArgs e)
        {
            Settings.Default.UpdatesCheck = updateCombo.SelectedIndex;
        }

        private void ViewLogFile_Click(object sender, EventArgs e)
        {
            try
            {
                Log.Flush();
                string logPath = Log.LogFileName;

                if (File.Exists(logPath))
                {
                    string tempLogPath = Path.Combine(Path.GetTempPath(), "FCopds.log");
                    File.Copy(logPath, tempLogPath, true);

                    ProcessStartInfo psi = new ProcessStartInfo
                    {
                        FileName = tempLogPath,
                        UseShellExecute = true
                    };
                    Process.Start(psi);
                }
                else
                {
                    Log.WriteLine(LogLevel.Warning, "Log file not found: {0}", logPath);
                }
            }
            catch (Exception ex)
            {
                Log.WriteLine(LogLevel.Error, "Failed to open log file: {0}", ex.Message);
            }
        }

        private void SortOrderCombo_SelectedIndexChanged(object sender, EventArgs e)
        {
            Settings.Default.SortOrder = sortOrderCombo.SelectedIndex;
        }

        private void NewBooksPeriodCombo_SelectedIndexChanged(object sender, EventArgs e)
        {
            Settings.Default.NewBooksPeriod = newBooksPeriodCombo.SelectedIndex;
        }

        #endregion

        #region TinyOPDS updates checker

        void UpdateChecker_Tick(object sender, EventArgs e)
        {
            // Disabled in FatCatOPDS
        }

        void UpdateChecker_CheckCompleted(object sender, UpdateCheckEventArgs e)
        {
            if (e.UpdateAvailable)
            {
                updateUrl = e.DownloadUrl;

                BeginInvoke((MethodInvoker)delegate
                {
                    notifyIcon.Visible = true;
                    notifyIcon.ShowBalloonTip(30000,
                        Localizer.Text("TinyOPDS: update found"),
                        string.Format(Localizer.Text("Version {0} is available. Click here to view releases."),
                            e.NewVersion),
                        ToolTipIcon.Info);
                });
            }
        }

        void NotifyIcon_BalloonTipClicked(object sender, EventArgs e)
        {
            if (!string.IsNullOrEmpty(updateUrl))
            {
                System.Diagnostics.Process.Start(updateUrl);
            }
        }

        void NotifyIcon_BalloonTipClosed(object sender, EventArgs e)
        {
            notifyIcon.Visible = Settings.Default.CloseToTray ||
                                WindowState == FormWindowState.Minimized ||
                                !Visible;
        }

        #endregion

        #region OPDS routes structure 

        private void InitializeOPDSStructure()
        {
            opdsStructure = new Dictionary<string, bool>
            {
                {"newdate", false},
                {"newtitle", false},
                {"authorsindex", true},
                {"author-details", true},
                {"author-series", true},
                {"author-no-series", true},
                {"author-alphabetic", true},
                {"author-by-date", true},
                {"sequencesindex", true},
                {"genres", true},
                {"downloads", true},
                {"downloads-by-date", true},
                {"downloads-alphabetic", true}
            };
        }

        private void LoadOPDSSettings()
        {
            try
            {
                string settingsString = GetOPDSStructureFromSettings();

                if (!string.IsNullOrEmpty(settingsString))
                {
                    ParseOPDSStructure(settingsString);
                }
            }
            catch (Exception ex)
            {
                Log.WriteLine(LogLevel.Error, "Error loading OPDS routes: {0}", ex.Message);
            }
        }

        private string GetOPDSStructureFromSettings()
        {
            return Settings.Default.OPDSStructure ??
                   "newdate:0;newtitle:0;authorsindex:1;author-details:1;author-series:1;author-no-series:1;author-alphabetic:1;author-by-date:1;sequencesindex:1;genres:1;downloads:1;downloads-by-date:1;downloads-alphabetic:1";
        }

        private void SaveOPDSStructureToSettings(string structure)
        {
            try
            {
                Settings.Default.OPDSStructure = structure;
                Settings.Default.Save();
                Log.WriteLine(LogLevel.Info, "OPDS routes saved: {0}", structure);
            }
            catch (Exception ex)
            {
                Log.WriteLine(LogLevel.Error, "Error saving OPDS routes: {0}", ex.Message);
            }
        }

        private void ParseOPDSStructure(string structure)
        {
            if (string.IsNullOrEmpty(structure)) return;

            string[] parts = structure.Split(';');
            foreach (string part in parts)
            {
                string[] keyValue = part.Split(':');
                if (keyValue.Length == 2 && opdsStructure.ContainsKey(keyValue[0]))
                {
                    opdsStructure[keyValue[0]] = keyValue[1] == "1";
                }
            }
        }

        private string SerializeOPDSStructure()
        {
            return string.Join(";", opdsStructure.Select(kvp => $"{kvp.Key}:{(kvp.Value ? "1" : "0")}"));
        }

        private void SaveOPDSSettings()
        {
            try
            {
                string structure = SerializeOPDSStructure();
                SaveOPDSStructureToSettings(structure);
            }
            catch (Exception ex)
            {
                Log.WriteLine(LogLevel.Error, "Error saving OPDS routes: {0}", ex.Message);
            }
        }

        private void BuildOPDSTree()
        {
            if (opdsStructure != null)
            {
                isLoading = true;
                treeViewOPDS.Nodes.Clear();

                TreeNode rootNode = new TreeNode(Localizer.Text("Root"))
                {
                    Tag = "root",
                    Checked = true
                };

                TreeNode newBooksNode = CreateTreeNode(Localizer.Text("New Books"), "newbooks-section", opdsStructure["newdate"] || opdsStructure["newtitle"]);
                newBooksNode.Nodes.Add(CreateTreeNode(Localizer.Text("New Books (by date)"), "newdate", opdsStructure["newdate"]));
                newBooksNode.Nodes.Add(CreateTreeNode(Localizer.Text("New Books (alphabetically)"), "newtitle", opdsStructure["newtitle"]));
                rootNode.Nodes.Add(newBooksNode);

                TreeNode authorsNode = CreateTreeNode(Localizer.Text("By Authors"), "authorsindex", opdsStructure["authorsindex"]);

                TreeNode authorDetailsNode = CreateTreeNode(Localizer.Text("Author's books"), "author-details", opdsStructure["author-details"]);
                authorDetailsNode.Nodes.Add(CreateTreeNode(Localizer.Text("Books by Series"), "author-series", opdsStructure["author-series"]));
                authorDetailsNode.Nodes.Add(CreateTreeNode(Localizer.Text("Books without Series"), "author-no-series", opdsStructure["author-no-series"]));
                authorDetailsNode.Nodes.Add(CreateTreeNode(Localizer.Text("Books Alphabetically"), "author-alphabetic", opdsStructure["author-alphabetic"]));
                authorDetailsNode.Nodes.Add(CreateTreeNode(Localizer.Text("Books by Date"), "author-by-date", opdsStructure["author-by-date"]));

                authorsNode.Nodes.Add(authorDetailsNode);
                rootNode.Nodes.Add(authorsNode);

                rootNode.Nodes.Add(CreateTreeNode(Localizer.Text("By Series"), "sequencesindex", opdsStructure["sequencesindex"]));
                rootNode.Nodes.Add(CreateTreeNode(Localizer.Text("By Genres"), "genres", opdsStructure["genres"]));

                TreeNode downloadsNode = CreateTreeNode(Localizer.Text("Downloaded books"), "downloads", opdsStructure["downloads"]);
                downloadsNode.Nodes.Add(CreateTreeNode(Localizer.Text("By download date"), "downloads-by-date", opdsStructure["downloads-by-date"]));
                downloadsNode.Nodes.Add(CreateTreeNode(Localizer.Text("Alphabetically"), "downloads-alphabetic", opdsStructure["downloads-alphabetic"]));
                rootNode.Nodes.Add(downloadsNode);

                treeViewOPDS.Nodes.Add(rootNode);
                treeViewOPDS.ExpandAll();

                UpdateTreeNodeStyles();
                isLoading = false;
            }
        }

        private TreeNode CreateTreeNode(string text, string tag, bool isChecked)
        {
            TreeNode node = new TreeNode(text)
            {
                Tag = tag,
                Checked = isChecked
            };
            return node;
        }

        private void UpdateTreeNodeStyles()
        {
            foreach (TreeNode node in treeViewOPDS.Nodes)
            {
                UpdateNodeStyle(node);
            }
        }

        private void UpdateNodeStyle(TreeNode node)
        {
            bool isEnabled = node.Checked;

            if (isEnabled)
            {
                node.NodeFont = new Font(treeViewOPDS.Font, FontStyle.Regular);
                node.ForeColor = Color.Black;
            }
            else
            {
                node.NodeFont = new Font(treeViewOPDS.Font, FontStyle.Regular);
                node.ForeColor = Color.Gray;
            }

            foreach (TreeNode childNode in node.Nodes)
            {
                UpdateNodeStyle(childNode);
            }
        }

        private void TreeViewOPDS_AfterCheck(object sender, TreeViewEventArgs e)
        {
            if (isLoading) return;

            TreeNode node = e.Node;
            string tag = node.Tag?.ToString();

            // Root node protection
            if (tag == "root" && !node.Checked)
            {
                isLoading = true;
                node.Checked = true;
                isLoading = false;
                return;
            }

            Log.WriteLine(LogLevel.Info, "OPDS route changed: {0} = {1}", tag, node.Checked);

            isLoading = true;
            try
            {
                // Update all child nodes recursively
                UpdateChildNodesRecursive(node, node.Checked);

                // Update parent node state based on children
                UpdateParentNodeState(node);

                // Sync structure from tree
                SyncStructureFromTree();

                // Update visual styles
                UpdateTreeNodeStyles();

                // Save and reload
                SaveAndReload();
            }
            finally
            {
                isLoading = false;
            }
        }

        private void UpdateChildNodesRecursive(TreeNode parentNode, bool isChecked)
        {
            foreach (TreeNode childNode in parentNode.Nodes)
            {
                string childTag = childNode.Tag?.ToString();

                if (childTag == "root") continue;

                childNode.Checked = isChecked;

                if (!string.IsNullOrEmpty(childTag) && opdsStructure.ContainsKey(childTag))
                {
                    opdsStructure[childTag] = isChecked;
                }

                if (childNode.Nodes.Count > 0)
                {
                    UpdateChildNodesRecursive(childNode, isChecked);
                }
            }
        }

        private void UpdateParentNodeState(TreeNode childNode)
        {
            TreeNode parent = childNode.Parent;
            if (parent == null) return;

            string parentTag = parent.Tag?.ToString();

            if (parentTag == "root") return;

            bool anyChildChecked = false;
            foreach (TreeNode sibling in parent.Nodes)
            {
                if (sibling.Checked)
                {
                    anyChildChecked = true;
                    break;
                }
            }

            if (!anyChildChecked && parent.Checked)
            {
                parent.Checked = false;

                if (!string.IsNullOrEmpty(parentTag) && opdsStructure.ContainsKey(parentTag))
                {
                    opdsStructure[parentTag] = false;
                }

                UpdateParentNodeState(parent);
            }
            else if (anyChildChecked && !parent.Checked)
            {
                parent.Checked = true;

                if (!string.IsNullOrEmpty(parentTag) && opdsStructure.ContainsKey(parentTag))
                {
                    opdsStructure[parentTag] = true;
                }

                UpdateParentNodeState(parent);
            }
        }

        private void SyncStructureFromTree()
        {
            foreach (TreeNode rootNode in treeViewOPDS.Nodes)
            {
                SyncStructureFromNode(rootNode);
            }
        }

        private void SyncStructureFromNode(TreeNode node)
        {
            string tag = node.Tag?.ToString();

            if (!string.IsNullOrEmpty(tag) && tag != "root" && opdsStructure.ContainsKey(tag))
            {
                opdsStructure[tag] = node.Checked;
            }

            foreach (TreeNode childNode in node.Nodes)
            {
                SyncStructureFromNode(childNode);
            }
        }

        private void ClearDownloadsButton_Click(object sender, EventArgs e)
        {
            if (MessageBox.Show(
                    Localizer.Text("Are you sure you want to clear download history?"),
                    Localizer.Text("Confirmation"),
                    MessageBoxButtons.YesNo,
                    MessageBoxIcon.Question) == DialogResult.Yes)
            {
                try
                {
                    Library.ClearDownloadHistory();
                }
                catch (Exception ex)
                {
                    Log.WriteLine(LogLevel.Error, "Error clearing download history: {0}", ex.Message);
                }
            }
        }

        private void ItemsPerOPDS_ValueChanged(object sender, EventArgs e)
        {
            Settings.Default.ItemsPerOPDSPage = (int)itemsPerOPDS.Value;
            Settings.Default.Save();
        }

        private void ItemsPerWeb_ValueChanged(object sender, EventArgs e)
        {
            Settings.Default.ItemsPerWebPage = (int)itemsPerWeb.Value;
            Settings.Default.Save();
        }

        private void RememberClients_CheckedChanged(object sender, EventArgs e)
        {
            Settings.Default.RememberClients = rememberClients.Checked;
            Settings.Default.Save();
        }

        private void WrongAttemptsCount_ValueChanged(object sender, EventArgs e)
        {
            Settings.Default.WrongAttemptsCount = (int)wrongAttemptsCount.Value;
            Settings.Default.Save();
        }

        private void StartMinimized_CheckedChanged(object sender, EventArgs e)
        {
            Settings.Default.StartMinimized = startMinimized.Checked;
            Settings.Default.Save();
        }

        private void FilterByLanguage_CheckedChanged(object sender, EventArgs e)
        {
            Settings.Default.FilterBooksByInterfaceLanguage = filterByLanguage.Checked;
            Settings.Default.Save();
        }

        private void ServerName_Validated(object sender, EventArgs e)
        {
            if (!string.IsNullOrWhiteSpace(serverName.Text))
            {
                Settings.Default.ServerName = serverName.Text;
                Settings.Default.Save();
            }
        }

        private void checkBox1_CheckedChanged(object sender, EventArgs e)
        {
            Settings.Default.DarkThemeOnWeb = darkTheme.Checked;
            Settings.Default.Save();
        }

        private const string DefaultHttpsDomainPlaceholder = "your.domain";

        private bool initializingHttpsControls = false;
        private bool issuingCertificate = false;
        private string lastHttpsError = string.Empty;

        private static bool IsPlaceholderDomain(string domain)
        {
            if (string.IsNullOrWhiteSpace(domain))
                return true;
            string normalized = domain.Trim();
            return string.Equals(normalized, DefaultHttpsDomainPlaceholder, StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(normalized, "your.domen", StringComparison.OrdinalIgnoreCase);
        }

        private static int ClampPort(int port, int fallback)
        {
            return (port >= 1 && port <= 65535) ? port : fallback;
        }

        private string SelectedHttpsMode
        {
            get
            {
                switch (httpsModeCombo.SelectedIndex)
                {
                    case 1: return "ManualPfx";
                    case 2: return "ExternalCaddy";
                    default: return "BuiltinAcme";
                }
            }
        }

        private void RefreshHttpsModeComboLabels()
        {
            bool prev = initializingHttpsControls;
            initializingHttpsControls = true;
            try
            {
                int idx = httpsModeCombo.SelectedIndex;
                httpsModeCombo.Items.Clear();
                httpsModeCombo.Items.Add(Localizer.Text("Built-in HTTPS (Let's Encrypt)"));
                httpsModeCombo.Items.Add(Localizer.Text("Manual .pfx certificate"));
                httpsModeCombo.Items.Add(Localizer.Text("External Caddy"));
                httpsModeCombo.SelectedIndex = (idx >= 0 && idx <= 2) ? idx : 0;
            }
            finally
            {
                initializingHttpsControls = prev;
            }
        }

        private void InitializeHttpsControls()
        {
            initializingHttpsControls = true;
            try
            {
                RefreshHttpsModeComboLabels();
                string savedMode = Settings.Default.HttpsMode ?? "BuiltinAcme";
                if (string.Equals(savedMode, "ManualPfx", StringComparison.OrdinalIgnoreCase))
                    httpsModeCombo.SelectedIndex = 1;
                else if (string.Equals(savedMode, "ExternalCaddy", StringComparison.OrdinalIgnoreCase))
                    httpsModeCombo.SelectedIndex = 2;
                else
                    httpsModeCombo.SelectedIndex = 0;

                httpsInternalIp.Text = upnpController?.LocalIP != null
                    ? upnpController.LocalIP.ToString()
                    : "127.0.0.1";
                httpsDomain.Text = string.IsNullOrWhiteSpace(Settings.Default.HttpsDomain)
                    ? DefaultHttpsDomainPlaceholder
                    : Settings.Default.HttpsDomain;
                httpsExternalIp.Text = Settings.Default.HttpsExternalIP ?? string.Empty;
                httpsExtPort.Value = ClampPort(Settings.Default.HttpsExternalPort, 443);
                httpsIntPort.Value = ClampPort(Settings.Default.HttpsInternalPort, 60443);
                acmeExtPort.Value = ClampPort(Settings.Default.HttpsAcmeExternalPort, 80);
                acmeIntPort.Value = ClampPort(Settings.Default.HttpsAcmeInternalPort, 3080);
                httpsAcmeEmail.Text = Settings.Default.HttpsAcmeEmail ?? string.Empty;
                httpsUseStaging.Checked = Settings.Default.HttpsUseStaging;
                manualPfxPath.Text = Settings.Default.HttpsManualPfxPath ?? string.Empty;
                manualPfxPassword.Text = CertificateStore.UnprotectString(Settings.Default.HttpsManualPfxPassword);
                caddyExePath.Text = Settings.Default.CaddyExePath ?? string.Empty;
            }
            finally
            {
                initializingHttpsControls = false;
            }
            UpdateHttpsModeControls();
            UpdateHttpsStatus();
        }

        private CaddyConfig BuildCurrentCaddyConfig()
        {
            int backendPort = 8080;
            int.TryParse(Settings.Default.ServerPort, out backendPort);
            if (backendPort < 1 || backendPort > 65535) backendPort = 8080;

            return new CaddyConfig
            {
                Domain = httpsDomain.Text,
                ExternalIP = httpsExternalIp.Text,
                InternalIP = httpsInternalIp.Text,
                BackendPort = backendPort,
                HttpsExternalPort = (int)httpsExtPort.Value,
                HttpsInternalPort = (int)httpsIntPort.Value,
                AcmeExternalPort = (int)acmeExtPort.Value,
                AcmeInternalPort = (int)acmeIntPort.Value,
                CaddyExePath = caddyExePath.Text
            };
        }

        private void SaveHttpsSettings()
        {
            Settings.Default.HttpsEnabled = httpsEnabled.Checked;
            Settings.Default.HttpsMode = SelectedHttpsMode;
            Settings.Default.HttpsDomain = IsPlaceholderDomain(httpsDomain.Text)
                ? string.Empty
                : httpsDomain.Text.Trim();
            Settings.Default.HttpsExternalIP = httpsExternalIp.Text.Trim();
            Settings.Default.HttpsExternalPort = (int)httpsExtPort.Value;
            Settings.Default.HttpsInternalPort = (int)httpsIntPort.Value;
            Settings.Default.HttpsAcmeExternalPort = (int)acmeExtPort.Value;
            Settings.Default.HttpsAcmeInternalPort = (int)acmeIntPort.Value;
            Settings.Default.HttpsAcmeEmail = httpsAcmeEmail.Text.Trim();
            Settings.Default.HttpsUseStaging = httpsUseStaging.Checked;
            Settings.Default.HttpsManualPfxPath = manualPfxPath.Text.Trim();
            Settings.Default.HttpsManualPfxPassword = CertificateStore.ProtectString(manualPfxPassword.Text);
            Settings.Default.CaddyExePath = caddyExePath.Text.Trim();
            Settings.Default.Save();
        }

        private void UpdateHttpsModeControls()
        {
            bool enabled = httpsEnabled.Checked;
            string mode = SelectedHttpsMode;
            bool isBuiltin = mode == "BuiltinAcme";
            bool isManual = mode == "ManualPfx";
            bool isCaddy = mode == "ExternalCaddy";

            foreach (Control ctrl in groupBoxHttps.Controls)
            {
                if (ctrl != httpsEnabled)
                    ctrl.Enabled = enabled;
            }
            if (httpsInternalIp != null)
                httpsInternalIp.Enabled = enabled;

            labelAcmePorts.Visible = acmeExtPort.Visible = labelAcmeArrow.Visible = acmeIntPort.Visible = !isManual;
            labelAcmeEmail.Visible = httpsAcmeEmail.Visible = httpsUseStaging.Visible = issueCertButton.Visible = isBuiltin;
            labelManualPfx.Visible = manualPfxPath.Visible = browsePfxButton.Visible = labelManualPfxPwd.Visible = manualPfxPassword.Visible = isManual;
            labelCaddyPath.Visible = caddyExePath.Visible = browseCaddyButton.Visible = openCaddyfileButton.Visible = caddyDownloadLink.Visible = isCaddy;
            httpsSniNoteLabel.Visible = !isCaddy;
        }

        private bool StartSelectedHttps(out string error)
        {
            error = null;
            lastHttpsError = string.Empty;
            string mode = SelectedHttpsMode;
            CaddyConfig cfg = BuildCurrentCaddyConfig();

            if (IsPlaceholderDomain(cfg.Domain))
            {
                error = Localizer.Text("Please replace 'your.domain' with your real domain name.");
                lastHttpsError = error;
                return false;
            }

            if (mode == "ExternalCaddy")
            {
                server?.StopHttps();
                AcmeCertificateManager.StopAutoRenewal();
                bool ok = CaddyManager.Start(cfg, out error);
                if (!ok) lastHttpsError = error ?? string.Empty;
                return ok;
            }

            CaddyManager.Stop();
            if (server == null)
            {
                error = Localizer.Text("HTTP server is not running.");
                lastHttpsError = error;
                return false;
            }

            if (!CaddyManager.ValidateConfig(cfg, out error))
            {
                lastHttpsError = error;
                return false;
            }

            X509Certificate2 cert = null;
            if (mode == "ManualPfx")
            {
                AcmeCertificateManager.StopAutoRenewal();
                cert = CertificateStore.ValidateAndLoadManualPfx(
                    manualPfxPath.Text,
                    manualPfxPassword.Text,
                    cfg.Domain,
                    out error);
            }
            else
            {
                string domain = CaddyManager.NormalizeDomain(cfg.Domain);
                cert = CertificateStore.LoadDomainCertificate(domain, httpsUseStaging.Checked);
                if (cert == null || cert.NotAfter.ToUniversalTime() <= DateTime.UtcNow)
                {
                    cert?.Dispose();
                    cert = null;
                    error = Localizer.Text("No valid certificate yet. Click 'Issue / Renew certificate'.");
                }
                else
                {
                    AcmeCertificateManager.StartAutoRenewal(
                        domain,
                        httpsAcmeEmail.Text,
                        cfg.AcmeInternalPort,
                        httpsUseStaging.Checked);
                }
            }

            if (cert == null)
            {
                lastHttpsError = error ?? string.Empty;
                return false;
            }

            try
            {
                server.StartHttps(cfg.HttpsInternalPort, cert);
                return true;
            }
            catch (Exception ex)
            {
                cert.Dispose();
                error = ex.Message;
                lastHttpsError = error;
                return false;
            }
        }

        private void StopAllHttps()
        {
            AcmeCertificateManager.StopAutoRenewal();
            CaddyManager.Stop();
            server?.StopHttps();
        }

        private void UpdateHttpsStatus()
        {
            if (httpsStatusLabel == null || IsDisposed)
                return;

            UpdateHttpsModeControls();
            CaddyConfig cfg = BuildCurrentCaddyConfig();
            string mode = SelectedHttpsMode;
            bool isRunning = mode == "ExternalCaddy"
                ? CaddyManager.IsRunning
                : (server != null && server.IsHttpsActive);

            if (!httpsEnabled.Checked)
            {
                httpsStatusLabel.Text = Localizer.Text("HTTPS: disabled");
                httpsToggleButton.Text = Localizer.Text("Start HTTPS");
            }
            else if (issuingCertificate)
            {
                httpsStatusLabel.Text = Localizer.Text("HTTPS: issuing certificate...");
                httpsToggleButton.Text = Localizer.Text("Start HTTPS");
            }
            else if (isRunning)
            {
                httpsStatusLabel.Text = mode == "ExternalCaddy"
                    ? Localizer.Text("HTTPS: running (Caddy)")
                    : Localizer.Text("HTTPS: running (built-in TLS)");
                httpsToggleButton.Text = Localizer.Text("Stop HTTPS");
            }
            else if (!string.IsNullOrEmpty(lastHttpsError) || (mode == "ExternalCaddy" && !string.IsNullOrEmpty(CaddyManager.LastError)))
            {
                string err = !string.IsNullOrEmpty(lastHttpsError) ? lastHttpsError : CaddyManager.LastError;
                httpsStatusLabel.Text = string.Format(Localizer.Text("HTTPS: error ({0})"), err);
                httpsToggleButton.Text = Localizer.Text("Start HTTPS");
            }
            else
            {
                httpsStatusLabel.Text = Localizer.Text("HTTPS: stopped");
                httpsToggleButton.Text = Localizer.Text("Start HTTPS");
            }

            string publicUrl = CaddyManager.BuildPublicHttpsUrl(cfg);
            httpsUrlLink.Text = string.IsNullOrEmpty(publicUrl) ? "- - - - - -" : publicUrl;

            UpdateCertificateInfoLabel(cfg, mode);
            UpdatePortsReminderLabel(cfg, mode);
        }

        private void UpdateCertificateInfoLabel(CaddyConfig cfg, string mode)
        {
            if (mode == "ExternalCaddy")
            {
                httpsCertInfoLabel.Text = Localizer.Text("Certificate: managed by Caddy");
                return;
            }

            X509Certificate2 active = server?.ActiveHttpsCertificate;
            if (active != null)
            {
                httpsCertInfoLabel.Text = string.Format(
                    Localizer.Text("Certificate: {0} | Valid until: {1:yyyy-MM-dd}"),
                    active.Subject,
                    active.NotAfter.ToLocalTime());
                return;
            }

            if (mode == "BuiltinAcme")
            {
                string domain = CaddyManager.NormalizeDomain(cfg.Domain);
                X509Certificate2 stored = !string.IsNullOrEmpty(domain)
                    ? CertificateStore.LoadDomainCertificate(domain, httpsUseStaging.Checked)
                    : null;
                if (stored != null)
                {
                    httpsCertInfoLabel.Text = string.Format(
                        Localizer.Text("Certificate ({0}): {1} | Valid until: {2:yyyy-MM-dd}"),
                        httpsUseStaging.Checked ? "Staging" : "Prod",
                        stored.Subject,
                        stored.NotAfter.ToLocalTime());
                    stored.Dispose();
                    return;
                }
            }

            httpsCertInfoLabel.Text = Localizer.Text("Certificate: none");
        }

        private void UpdatePortsReminderLabel(CaddyConfig cfg, string mode)
        {
            if (!httpsEnabled.Checked)
            {
                httpsPortsReminderLabel.Text = string.Format(
                    Localizer.Text("HTTPS is disabled. Standard HTTP works on port {0} (with optional UPnP forwarding on the Server tab)."),
                    cfg.BackendPort);
                return;
            }

            string domain = CaddyManager.NormalizeDomain(cfg.Domain);
            string extIp = string.IsNullOrWhiteSpace(cfg.ExternalIP) ? "<external-IP>" : cfg.ExternalIP.Trim();
            string intIp = string.IsNullOrWhiteSpace(cfg.InternalIP) ? "<internal-IP>" : cfg.InternalIP.Trim();
            string shownDomain = string.IsNullOrEmpty(domain) ? "<domain>" : domain;

            if (mode == "ManualPfx")
            {
                httpsPortsReminderLabel.Text = string.Format(
                    Localizer.Text("Router port forwarding (NAT) to {0}:\r\n" +
                                   "1) TCP {1} -> {0}:{2} (HTTPS traffic)\r\n" +
                                   "Port 80 is not required in manual .pfx mode. DNS: A-record {3} -> {4}."),
                    intIp, cfg.HttpsExternalPort, cfg.HttpsInternalPort, shownDomain, extIp);
                return;
            }

            httpsPortsReminderLabel.Text = string.Format(
                Localizer.Text("Router port forwarding (NAT) to {0}:\r\n" +
                               "1) TCP {1} -> {0}:{2} (HTTPS traffic)\r\n" +
                               "2) TCP {3} -> {0}:{4} (HTTP ACME for automatic SSL certificate)\r\n" +
                               "DNS: point A-record for {5} to {6}."),
                intIp,
                cfg.HttpsExternalPort, cfg.HttpsInternalPort,
                cfg.AcmeExternalPort, cfg.AcmeInternalPort,
                shownDomain, extIp);
        }

        private void HttpsModeCombo_SelectedIndexChanged(object sender, EventArgs e)
        {
            if (initializingHttpsControls)
                return;

            SaveHttpsSettings();
            lastHttpsError = string.Empty;
            if (httpsEnabled.Checked)
            {
                StopAllHttps();
                string err;
                StartSelectedHttps(out err);
            }
            UpdateHttpsStatus();
        }

        private void HttpsSettings_Changed(object sender, EventArgs e)
        {
            if (initializingHttpsControls)
                return;
            SaveHttpsSettings();
            UpdateHttpsStatus();
        }

        private void HttpsEnabled_CheckedChanged(object sender, EventArgs e)
        {
            if (initializingHttpsControls)
                return;

            SaveHttpsSettings();
            if (httpsEnabled.Checked)
            {
                if (string.IsNullOrWhiteSpace(httpsDomain.Text))
                {
                    initializingHttpsControls = true;
                    try { httpsDomain.Text = DefaultHttpsDomainPlaceholder; }
                    finally { initializingHttpsControls = false; }
                }

                if (!IsPlaceholderDomain(httpsDomain.Text))
                {
                    string err;
                    if (!StartSelectedHttps(out err))
                        MessageBox.Show(err, Localizer.Text("Warning"), MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
            }
            else
            {
                StopAllHttps();
                lastHttpsError = string.Empty;
            }
            UpdateHttpsStatus();
        }

        private void HttpsToggleButton_Click(object sender, EventArgs e)
        {
            SaveHttpsSettings();
            string mode = SelectedHttpsMode;
            bool isRunning = mode == "ExternalCaddy"
                ? CaddyManager.IsRunning
                : (server != null && server.IsHttpsActive);

            if (isRunning)
            {
                StopAllHttps();
            }
            else
            {
                string err;
                if (!StartSelectedHttps(out err))
                    MessageBox.Show(err, Localizer.Text("Warning"), MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            UpdateHttpsStatus();
        }

        private async void IssueCertButton_Click(object sender, EventArgs e)
        {
            if (issuingCertificate)
                return;

            SaveHttpsSettings();
            CaddyConfig cfg = BuildCurrentCaddyConfig();
            if (IsPlaceholderDomain(cfg.Domain))
            {
                MessageBox.Show(
                    Localizer.Text("Please replace 'your.domain' with your real domain name."),
                    Localizer.Text("Warning"),
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Warning);
                return;
            }
            string err;
            if (!CaddyManager.ValidateConfig(cfg, out err))
            {
                MessageBox.Show(err, Localizer.Text("Warning"), MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            string domain = CaddyManager.NormalizeDomain(cfg.Domain);
            string email = httpsAcmeEmail.Text.Trim();
            int acmePort = cfg.AcmeInternalPort;
            bool staging = httpsUseStaging.Checked;

            issuingCertificate = true;
            issueCertButton.Enabled = false;
            lastHttpsError = string.Empty;
            UpdateHttpsStatus();

            try
            {
                string issueError = null;
                X509Certificate2 cert = await Task.Run(() =>
                    AcmeCertificateManager.ObtainOrRenewCertificate(domain, email, acmePort, staging, out issueError));

                if (cert == null)
                {
                    lastHttpsError = issueError ?? "ACME failed";
                    MessageBox.Show(lastHttpsError, Localizer.Text("Warning"), MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
                else
                {
                    if (httpsEnabled.Checked && SelectedHttpsMode == "BuiltinAcme" && server != null)
                    {
                        if (server.IsHttpsActive)
                            server.UpdateHttpsCertificate(cert);
                        else
                            server.StartHttps(cfg.HttpsInternalPort, cert);

                        AcmeCertificateManager.StartAutoRenewal(domain, email, acmePort, staging);
                    }
                    else
                    {
                        cert.Dispose();
                    }

                    MessageBox.Show(
                        string.Format(Localizer.Text("Certificate issued for {0} ({1})."), domain, staging ? "Staging" : "Production"),
                        Localizer.Text("Security"),
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Information);
                }
            }
            catch (Exception ex)
            {
                lastHttpsError = ex.Message;
                MessageBox.Show(ex.Message, Localizer.Text("Error"), MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                issuingCertificate = false;
                issueCertButton.Enabled = httpsEnabled.Checked;
                UpdateHttpsStatus();
            }
        }

        private void BrowsePfxButton_Click(object sender, EventArgs e)
        {
            using (OpenFileDialog dlg = new OpenFileDialog())
            {
                dlg.Filter = "PFX / PKCS#12 (*.pfx;*.p12)|*.pfx;*.p12|All files (*.*)|*.*";
                if (dlg.ShowDialog(this) != DialogResult.OK)
                    return;

                string err;
                X509Certificate2 cert = CertificateStore.ValidateAndLoadManualPfx(
                    dlg.FileName,
                    manualPfxPassword.Text,
                    httpsDomain.Text,
                    out err);
                if (cert == null)
                {
                    MessageBox.Show(err, Localizer.Text("Warning"), MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
                cert.Dispose();

                manualPfxPath.Text = dlg.FileName;
                SaveHttpsSettings();
                UpdateHttpsStatus();
            }
        }

        private void CaddyDownloadLink_LinkClicked(object sender, LinkLabelLinkClickedEventArgs e)
        {
            try
            {
                Process.Start(new ProcessStartInfo("https://github.com/caddyserver/caddy/releases/latest")
                {
                    UseShellExecute = true
                });
            }
            catch (Exception ex)
            {
                MessageBox.Show(ex.Message, Localizer.Text("Error"), MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private void BrowseCaddyButton_Click(object sender, EventArgs e)
        {
            using (OpenFileDialog dlg = new OpenFileDialog())
            {
                dlg.Filter = "Caddy executable (caddy.exe)|caddy.exe|All files (*.*)|*.*";
                if (dlg.ShowDialog(this) == DialogResult.OK)
                {
                    caddyExePath.Text = dlg.FileName;
                    SaveHttpsSettings();
                    UpdateHttpsStatus();
                }
            }
        }

        private void OpenCaddyfileButton_Click(object sender, EventArgs e)
        {
            try
            {
                CaddyConfig cfg = BuildCurrentCaddyConfig();
                string err;
                if (!CaddyManager.ValidateConfig(cfg, out err))
                {
                    MessageBox.Show(err, Localizer.Text("Warning"), MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
                string path = CaddyManager.WriteCaddyfile(cfg);
                try
                {
                    Process.Start("notepad.exe", "\"" + path + "\"");
                }
                catch
                {
                    Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show(ex.Message, Localizer.Text("Error"), MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private void clearAuthorizedClients_Click(object sender, EventArgs e)
        {
            AuthRateLimiter.ClearAll();
            HttpProcessor.ClearAllAuthorizedClients();
            if (statBannedClients != null) statBannedClients.Text = "0";
        }

        private void UpdateFirewallStatus()
        {
            if (firewallStatusLabel == null || IsDisposed)
                return;

            string stateText = Settings.Default.FirewallEnabled
                ? Localizer.Text("enabled")
                : Localizer.Text("disabled");
            firewallStatusLabel.Text = string.Format(
                Localizer.Text("Firewall: {0} | Rules: {1} | Blocked: {2} | File: {3}"),
                stateText,
                IpFirewall.RulesCount,
                HttpServer.ServerStatistics.FirewallBlocked,
                IpFirewall.BlacklistFilePath);
        }

        private void FirewallEnabled_CheckedChanged(object sender, EventArgs e)
        {
            Settings.Default.FirewallEnabled = firewallEnabled.Checked;
            Settings.Default.Save();
            IpFirewall.Configure(Settings.Default.FirewallBlacklistPath);
            UpdateFirewallStatus();
        }

        private void OpenBlacklistButton_Click(object sender, EventArgs e)
        {
            try
            {
                string path = IpFirewall.EnsureBlacklistFileExists(Settings.Default.FirewallBlacklistPath);
                IpFirewall.Configure(Settings.Default.FirewallBlacklistPath);
                try
                {
                    Process.Start("notepad.exe", "\"" + path + "\"");
                }
                catch
                {
                    Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show(ex.Message, Localizer.Text("Error"), MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private void LoadBlacklistButton_Click(object sender, EventArgs e)
        {
            using (OpenFileDialog dlg = new OpenFileDialog())
            {
                dlg.Filter = "IP list files (*.txt;*.csv;*.list)|*.txt;*.csv;*.list|All files (*.*)|*.*";
                if (dlg.ShowDialog(this) != DialogResult.OK)
                    return;

                try
                {
                    FirewallImportResult res = IpFirewall.ImportFromFile(dlg.FileName, Settings.Default.FirewallBlacklistPath);
                    UpdateFirewallStatus();
                    MessageBox.Show(
                        string.Format(Localizer.Text("Added: {0}, duplicates: {1}, skipped: {2}"), res.Added, res.Duplicates, res.Skipped),
                        Localizer.Text("Security"),
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Information);
                }
                catch (Exception ex)
                {
                    MessageBox.Show(ex.Message, Localizer.Text("Error"), MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
            }
        }

        private void AddBlockedIpsButton_Click(object sender, EventArgs e)
        {
            if (string.IsNullOrWhiteSpace(firewallIpInput.Text))
                return;

            try
            {
                FirewallImportResult res = IpFirewall.AppendEntriesFromText(firewallIpInput.Text, Settings.Default.FirewallBlacklistPath);
                if (res.Added > 0 || res.Duplicates > 0)
                    firewallIpInput.Clear();

                UpdateFirewallStatus();
                MessageBox.Show(
                    string.Format(Localizer.Text("Added: {0}, duplicates: {1}, skipped: {2}"), res.Added, res.Duplicates, res.Skipped),
                    Localizer.Text("Security"),
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Information);
            }
            catch (Exception ex)
            {
                MessageBox.Show(ex.Message, Localizer.Text("Error"), MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private void SaveAndReload()
        {
            try
            {
                SaveOPDSSettings();
                Log.WriteLine(LogLevel.Info, "OPDS routes configuration changed, reloading server structure");
            }
            catch (Exception ex)
            {
                Log.WriteLine(LogLevel.Error, "Error in SaveAndReload: {0}", ex.Message);
            }
        }

        #endregion
    }
}