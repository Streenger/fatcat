/*
 * This file is part of FatCatOPDS server project (based on TinyOPDS)
 * Copyright (c) 2026 Rid Streenger (rid@streenger.net)
 * SPDX-License-Identifier: MIT
 */

using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Windows.Forms;
using TinyOPDS.Properties;
using TinyOPDS.Server;

namespace TinyOPDS
{
    public partial class MainForm
    {
        private TextBox smtpHostBox;
        private NumericUpDown smtpPortBox;
        private CheckBox smtpSslBox;
        private TextBox smtpUserBox;
        private TextBox smtpPassBox;
        private TextBox smtpFromBox;
        private Label uploadsPendingLabel;
        private CheckBox normalizeLibraryCheck;
        private ToolTip scannerToolTip;
        private bool initializingSmtpControls;
        private Label authUserSearchLabel;
        private TextBox authUserSearchBox;
        private Button authUserSearchBtn;
        private Button authUserRefreshBtn;
        private Button authUserResetPassBtn;
        private Label authUserCountLabel;
        private DataGridView authUsersGrid;

        private void InitializeFatCatBrandingAndAdminUi()
        {
            Text = "FatCatOPDS server v. 1.1.0.1 (@Rid_Streenger)";
            if (appName != null) appName.Text = "FatCatOPDS";
            if (appVersion != null) appVersion.Text = "version 1.1.0.1 (@Rid_Streenger)";
            if (label19 != null) label19.Text = "Copyright © 2026 Rid Streenger (rid@streenger.net)";
            if (linkLabel1 != null) linkLabel1.Text = "https://github.com/Streenger/fatcat";

            try
            {
                // Hide upstream Donate button until our own payment details are ready
            if (pictureBox2 != null)
            {
                pictureBox2.Visible = false;
                pictureBox2.Enabled = false;
            }

            if (tabPage4 != null && tabPage4.Controls["fatcatCreditsBox"] == null)
                {
                    tabPage4.AutoScroll = true;
                    var creditsBox = new TextBox
                    {
                        Name = "fatcatCreditsBox",
                        Multiline = true,
                        ReadOnly = true,
                        WordWrap = true,
                        ScrollBars = ScrollBars.Vertical,
                        BackColor = SystemColors.Info,
                        BorderStyle = BorderStyle.FixedSingle,
                        Dock = DockStyle.Bottom,
                        Height = 96,
                        TabStop = false,
                        Text =
                            "FatCatOPDS v. 1.1.0.1 (@Rid_Streenger) — Copyright © 2026 Rid Streenger (rid@streenger.net)\r\n" +
                            "Основан на TinyOPDS — SeNSSoFT (sensboston): https://github.com/sensboston/tinyopds (MIT)\r\n" +
                            "Модули HTTPS / API:\r\n" +
                            " • Certes (ACME v2 Let's Encrypt): https://github.com/fszlin/certes (MIT)\r\n" +
                            " • BouncyCastle.Crypto: https://github.com/bcgit/bc-csharp (MIT X11)\r\n" +
                            " • Newtonsoft.Json: https://github.com/JamesNK/Newtonsoft.Json (MIT)\r\n" +
                            " • Caddy (опциональный внешний прокси): https://github.com/caddyserver/caddy (Apache 2.0)"
                    };
                    tabPage4.Controls.Add(creditsBox);
                    creditsBox.BringToFront();
                }
            }
            catch { }

            // Auth tab: hide legacy Basic Auth & Remember Clients checkboxes
            if (useHTTPAuth != null) { useHTTPAuth.Visible = false; useHTTPAuth.Enabled = false; }
            if (rememberClients != null) { rememberClients.Visible = false; rememberClients.Enabled = false; }

            // Misc tab: disable upstream TinyOPDS update checks in FatCatOPDS
            if (updateCombo != null)
            {
                updateCombo.SelectedIndex = 0;
                updateCombo.Enabled = false;
            }
            if (label32 != null)
            {
                label32.Text = "Проверка обновлений (отключена):";
            }

            if (tabPage5 != null && tabPage5.Controls["webAuthInfoLabel"] == null)
            {
                var info = new Label
                {
                    Name = "webAuthInfoLabel",
                    Location = new Point(useHTTPAuth != null ? useHTTPAuth.Left : 20, 12),
                    Size = new Size(Math.Max(380, tabPage5.ClientSize.Width - 40), 34),
                    Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
                    Text = "Зарегистрированные пользователи WebGUI (email + пароль). Защита от подбора: бан по IP после 100 неудачных попыток за 1 час."
                };
                tabPage5.Controls.Add(info);
            }

            BuildAuthUsersControls();

            if (clearAuthorizedClients != null)
            {
                clearAuthorizedClients.Text = "Сбросить блокировки IP и сессии";
            }

            BuildScannerNormalizationControl();
            BuildSmtpAndUploadsControls();
            RefreshCatalogOptionSizes();
        }

        private void BuildScannerNormalizationControl()
        {
            if (tabPage1 == null || tabPage1.Controls["normalizeLibraryCheck"] != null)
                return;

            int left = label5 != null ? label5.Left : 16;
            int top = 260;
            if (label5 != null && booksProcessed != null)
                top = Math.Max(label5.Bottom, booksProcessed.Bottom) + 10;
            else if (label5 != null)
                top = label5.Bottom + 10;

            normalizeLibraryCheck = new CheckBox
            {
                Name = "normalizeLibraryCheck",
                Text = Localizer.Language == "ru" ? "Нормализация" : (Localizer.Language == "uk" ? "Нормалізація" : "Normalization"),
                Location = new Point(left, top),
                AutoSize = false,
                Checked = Settings.Default.NormalizeLibrary,
                UseVisualStyleBackColor = true,
                Anchor = AnchorStyles.Top | AnchorStyles.Left
            };
            normalizeLibraryCheck.CheckedChanged += (s, e) =>
            {
                Settings.Default.NormalizeLibrary = normalizeLibraryCheck.Checked;
                Settings.Default.Save();
            };

            scannerToolTip = new ToolTip();
            scannerToolTip.SetToolTip(
                normalizeLibraryCheck,
                "Разбиение составных архивов, перепаковка одиночных FB2/EPUB и перенос битых файлов/дубликатов перед сканированием");

            tabPage1.Controls.Add(normalizeLibraryCheck);
            normalizeLibraryCheck.BringToFront();
        }

        protected override void OnDpiChanged(DpiChangedEventArgs e)
        {
            base.OnDpiChanged(e);
            RefreshCatalogOptionSizes();
        }

        private void RefreshCatalogOptionSizes()
        {
            if (tabPage6 == null) return;

            float dpiScale = 1.0f;
            try
            {
                using (Graphics g = CreateGraphics())
                    dpiScale = Math.Max(1.0f, g.DpiX / 96f);
            }
            catch { }

            int glyphAndPad = (int)Math.Ceiling(26 * dpiScale);
            int padY = (int)Math.Ceiling(6 * dpiScale);

            ResizeSingleLineOption(radioButton1, glyphAndPad, padY);
            ResizeSingleLineOption(radioButton2, glyphAndPad, padY);
            ResizeSingleLineOption(filterByLanguage, glyphAndPad, padY);
            ResizeSingleLineOption(normalizeLibraryCheck, glyphAndPad, padY);
            ResizeSingleLineOption(openPort, glyphAndPad, padY);
            ResizeSingleLineOption(firewallEnabled, glyphAndPad, padY);

            if (groupBox1 != null && radioButton1 != null && radioButton2 != null)
            {
                int leftMargin = (int)Math.Ceiling(12 * dpiScale);
                int gap = (int)Math.Ceiling(14 * dpiScale);
                int rightMargin = (int)Math.Ceiling(14 * dpiScale);

                radioButton1.Left = leftMargin;
                radioButton2.Left = radioButton1.Right + gap;

                int minForRadios = radioButton2.Right + rightMargin;
                int minForTitle = 0;
                if (!string.IsNullOrEmpty(groupBox1.Text))
                {
                    minForTitle = TextRenderer.MeasureText(
                        groupBox1.Text,
                        groupBox1.Font,
                        new Size(int.MaxValue, int.MaxValue),
                        TextFormatFlags.SingleLine | TextFormatFlags.NoClipping).Width + (int)Math.Ceiling(28 * dpiScale);
                }

                int targetW = Math.Max(minForRadios, minForTitle);
                if (groupBox1.Width < targetW)
                    groupBox1.Width = targetW;
            }

            EnsureReadableLabelSizes(tabControl1, dpiScale);
        }

        private static readonly System.Collections.Generic.HashSet<string> DynamicValueLabels = new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "booksInDB", "booksFound", "skippedBooks", "invalidBooks", "duplicates",
            "booksProcessed", "elapsedTime", "startTime", "rate", "status",
            "statGoodLogins", "statWrongLogins", "statBannedClients", "statFirewallBlocked",
            "labelFirewallBlocked"
        };

        private static readonly System.Collections.Generic.HashSet<string> MultiLineManagedLabels = new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "httpsPortsReminderLabel", "httpsSniNoteLabel", "httpsCertInfoLabel",
            "firewallStatusLabel", "uploadsPendingLabel"
        };

        private void EnsureReadableLabelSizes(Control root, float dpiScale)
        {
            if (root == null) return;
            int padY = (int)Math.Ceiling(4 * dpiScale);
            int padX = (int)Math.Ceiling(6 * dpiScale);

            foreach (Control ctrl in root.Controls)
            {
                if (ctrl is TextBoxBase) continue;

                if (ctrl is Label lbl)
                {
                    if (lbl.Dock != DockStyle.None || MultiLineManagedLabels.Contains(lbl.Name))
                        continue;

                    if (DynamicValueLabels.Contains(lbl.Name))
                    {
                        lbl.AutoSize = true;
                        continue;
                    }

                    string sample = string.IsNullOrEmpty(lbl.Text) ? "Ag" : lbl.Text;
                    Size single = TextRenderer.MeasureText(
                        sample,
                        lbl.Font,
                        new Size(int.MaxValue, int.MaxValue),
                        TextFormatFlags.SingleLine | TextFormatFlags.NoClipping);

                    int minH = single.Height + padY;
                    if (lbl.Height < minH)
                        lbl.Height = minH;

                    if (!lbl.AutoSize && !string.IsNullOrEmpty(lbl.Text) && !lbl.Text.Contains("\n") && lbl.Height <= minH + 4)
                    {
                        bool rightAligned = lbl.TextAlign == ContentAlignment.TopRight ||
                                            lbl.TextAlign == ContentAlignment.MiddleRight ||
                                            lbl.TextAlign == ContentAlignment.BottomRight;
                        if (!rightAligned && lbl.Width < single.Width + padX)
                        {
                            int maxW = lbl.Parent != null ? Math.Max(lbl.Width, lbl.Parent.ClientSize.Width - lbl.Left - 6) : single.Width + padX;
                            lbl.Width = Math.Min(single.Width + padX, maxW);
                        }
                    }
                }
                else if (ctrl is CheckBox || ctrl is RadioButton)
                {
                    var btn = (ButtonBase)ctrl;
                    string sample = string.IsNullOrEmpty(btn.Text) ? "Ag" : btn.Text;
                    Size single = TextRenderer.MeasureText(
                        sample,
                        btn.Font,
                        new Size(int.MaxValue, int.MaxValue),
                        TextFormatFlags.SingleLine | TextFormatFlags.NoClipping);
                    int minH = single.Height + padY;
                    if (!btn.AutoSize && btn.Height < minH)
                        btn.Height = minH;
                }

                if (ctrl.HasChildren)
                    EnsureReadableLabelSizes(ctrl, dpiScale);
            }
        }

        private static void ResizeSingleLineOption(ButtonBase ctrl, int glyphAndPad, int padY)
        {
            if (ctrl == null || string.IsNullOrEmpty(ctrl.Text)) return;
            ctrl.AutoSize = false;
            Size textSize = TextRenderer.MeasureText(
                ctrl.Text,
                ctrl.Font,
                new Size(int.MaxValue, int.MaxValue),
                TextFormatFlags.SingleLine | TextFormatFlags.NoClipping);
            int w = textSize.Width + glyphAndPad;
            int h = Math.Max(ctrl.Height, textSize.Height + padY);
            ctrl.Size = new Size(w, h);
        }

        private void TabPageSecurity_Resize(object sender, EventArgs e)
        {
            LayoutSecurityTab();
        }

        private void TabPageAuth_Resize(object sender, EventArgs e)
        {
            LayoutAuthTab();
        }

        private void TabControl1_LayoutRefresh(object sender, EventArgs e)
        {
            if (tabControl1.SelectedTab == tabPageSecurity)
                LayoutSecurityTab();
            else if (tabControl1.SelectedTab == tabPage5)
            {
                LayoutAuthTab();
                RefreshAuthUsersList();
            }
            else if (tabControl1.SelectedTab == tabPage7)
                tabPage7.PerformLayout();

            if (tabControl1.SelectedTab != null)
            {
                float dpiScale = 1.0f;
                try { using (Graphics g = CreateGraphics()) dpiScale = Math.Max(1.0f, g.DpiX / 96f); } catch { }
                EnsureReadableLabelSizes(tabControl1.SelectedTab, dpiScale);
            }
        }

        private void BuildAuthUsersControls()
        {
            if (tabPage5 == null || authUsersGrid != null) return;

            if (dataGridView1 != null)
            {
                dataGridView1.Visible = false;
                dataGridView1.Enabled = false;
            }
            if (banClients != null) banClients.Visible = false;
            if (wrongAttemptsCount != null) wrongAttemptsCount.Visible = false;
            if (label24 != null) label24.Visible = false;

            authUserSearchLabel = new Label
            {
                Name = "authUserSearchLabel",
                Text = "Поиск (email):",
                AutoSize = true,
                Tag = "auth-users-ui"
            };
            authUserSearchBox = new TextBox
            {
                Name = "authUserSearchBox",
                Width = 220,
                Tag = "auth-users-ui"
            };
            authUserSearchBox.KeyDown += (s, e) =>
            {
                if (e.KeyCode == Keys.Enter)
                {
                    e.SuppressKeyPress = true;
                    RefreshAuthUsersList();
                }
            };
            authUserSearchBtn = new Button
            {
                Name = "authUserSearchBtn",
                Text = "Найти",
                Width = 74,
                Height = 26,
                UseVisualStyleBackColor = true,
                Tag = "auth-users-ui"
            };
            authUserSearchBtn.Click += (s, e) => RefreshAuthUsersList();

            authUserRefreshBtn = new Button
            {
                Name = "authUserRefreshBtn",
                Text = "Обновить",
                Width = 86,
                Height = 26,
                UseVisualStyleBackColor = true,
                Tag = "auth-users-ui"
            };
            authUserRefreshBtn.Click += (s, e) => RefreshAuthUsersList();

            authUserResetPassBtn = new Button
            {
                Name = "authUserResetPassBtn",
                Text = "Сменить пароль...",
                Width = 132,
                Height = 26,
                UseVisualStyleBackColor = true,
                Tag = "auth-users-ui"
            };
            authUserResetPassBtn.Click += (s, e) => OpenResetPasswordForSelectedUser();

            authUserCountLabel = new Label
            {
                Name = "authUserCountLabel",
                Text = "Пользователей: 0",
                AutoSize = true,
                Tag = "auth-users-ui"
            };

            authUsersGrid = new DataGridView
            {
                Name = "authUsersGrid",
                ReadOnly = true,
                AllowUserToAddRows = false,
                AllowUserToDeleteRows = false,
                AllowUserToResizeRows = false,
                RowHeadersVisible = false,
                SelectionMode = DataGridViewSelectionMode.FullRowSelect,
                MultiSelect = false,
                AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
                BackgroundColor = SystemColors.Window,
                Tag = "auth-users-ui"
            };
            authUsersGrid.Columns.Add(new DataGridViewTextBoxColumn { Name = "colId", HeaderText = "ID", FillWeight = 10 });
            authUsersGrid.Columns.Add(new DataGridViewTextBoxColumn { Name = "colEmail", HeaderText = "Email", FillWeight = 32 });
            authUsersGrid.Columns.Add(new DataGridViewTextBoxColumn { Name = "colName", HeaderText = "Имя", FillWeight = 20 });
            authUsersGrid.Columns.Add(new DataGridViewTextBoxColumn { Name = "colVerified", HeaderText = "Подтв.", FillWeight = 10 });
            authUsersGrid.Columns.Add(new DataGridViewTextBoxColumn { Name = "colCreated", HeaderText = "Регистрация", FillWeight = 14 });
            authUsersGrid.Columns.Add(new DataGridViewTextBoxColumn { Name = "colLastLogin", HeaderText = "Вход", FillWeight = 14 });
            authUsersGrid.CellDoubleClick += (s, e) =>
            {
                if (e.RowIndex >= 0) OpenResetPasswordForSelectedUser();
            };

            tabPage5.Controls.Add(authUserSearchLabel);
            tabPage5.Controls.Add(authUserSearchBox);
            tabPage5.Controls.Add(authUserSearchBtn);
            tabPage5.Controls.Add(authUserRefreshBtn);
            tabPage5.Controls.Add(authUserResetPassBtn);
            tabPage5.Controls.Add(authUserCountLabel);
            tabPage5.Controls.Add(authUsersGrid);

            RefreshAuthUsersList();
        }

        private void RefreshAuthUsersList()
        {
            if (authUsersGrid == null) return;
            try
            {
                authUsersGrid.Rows.Clear();
                if (UserService.Repository == null)
                {
                    if (authUserCountLabel != null) authUserCountLabel.Text = "БД пользователей не готова";
                    return;
                }

                string filter = authUserSearchBox != null ? authUserSearchBox.Text.Trim() : string.Empty;
                var users = UserService.Repository.GetUsers(filter, 500);
                foreach (var u in users)
                {
                    string created = u.CreatedAtTicks > 0 ? new DateTime(u.CreatedAtTicks, DateTimeKind.Utc).ToLocalTime().ToString("dd.MM.yyyy HH:mm") : "—";
                    string lastLogin = u.LastLoginAtTicks.HasValue && u.LastLoginAtTicks.Value > 0 ? new DateTime(u.LastLoginAtTicks.Value, DateTimeKind.Utc).ToLocalTime().ToString("dd.MM.yyyy HH:mm") : "—";
                    int idx = authUsersGrid.Rows.Add(
                        u.Id,
                        u.Email ?? string.Empty,
                        u.DisplayName ?? string.Empty,
                        u.EmailVerified ? "Да" : "Нет",
                        created,
                        lastLogin);
                    authUsersGrid.Rows[idx].Tag = u;
                }
                if (authUserCountLabel != null)
                    authUserCountLabel.Text = "Пользователей: " + users.Count;
            }
            catch (Exception ex)
            {
                if (authUserCountLabel != null)
                    authUserCountLabel.Text = "Ошибка: " + ex.Message;
            }
        }

        private void OpenResetPasswordForSelectedUser()
        {
            if (authUsersGrid == null || authUsersGrid.SelectedRows.Count == 0)
            {
                MessageBox.Show(this, "Выберите пользователя в списке.", "Смена пароля", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            var user = authUsersGrid.SelectedRows[0].Tag as TinyOPDS.Data.UserRecord;
            if (user == null) return;

            using (var dlg = new Form())
            {
                dlg.Text = "Смена пароля пользователя";
                dlg.FormBorderStyle = FormBorderStyle.FixedDialog;
                dlg.StartPosition = FormStartPosition.CenterParent;
                dlg.MinimizeBox = false;
                dlg.MaximizeBox = false;
                dlg.ClientSize = new Size(440, 235);
                dlg.Font = Font;

                var lblUser = new Label
                {
                    Left = 14, Top = 14, Width = 412, Height = 22,
                    Text = string.Format("Пользователь: {0} ({1})", user.Email, user.DisplayName)
                };
                var lblNew = new Label { Left = 14, Top = 48, Width = 160, Height = 20, Text = "Новый пароль (мин. 8):" };
                var txtNew = new TextBox { Left = 180, Top = 45, Width = 244, UseSystemPasswordChar = true };
                var lblConf = new Label { Left = 14, Top = 80, Width = 160, Height = 20, Text = "Повторите пароль:" };
                var txtConf = new TextBox { Left = 180, Top = 77, Width = 244, UseSystemPasswordChar = true };
                var chkShow = new CheckBox { Left = 180, Top = 106, Width = 180, Text = "Показать пароль" };
                chkShow.CheckedChanged += (s, e) =>
                {
                    txtNew.UseSystemPasswordChar = !chkShow.Checked;
                    txtConf.UseSystemPasswordChar = !chkShow.Checked;
                };
                var chkClearState = new CheckBox
                {
                    Left = 14, Top = 134, Width = 412, Height = 40,
                    Checked = true,
                    Text = "Сбросить зашифрованный прогресс и закладки\r\n(шифруются старым паролем; активные сессии будут завершены)"
                };
                var btnOk = new Button { Text = "Сохранить", Left = 244, Top = 188, Width = 90, Height = 30 };
                var btnCancel = new Button { Text = "Отмена", Left = 340, Top = 188, Width = 84, Height = 30, DialogResult = DialogResult.Cancel };

                btnOk.Click += (s, e) =>
                {
                    if (txtNew.Text.Length < 8)
                    {
                        MessageBox.Show(dlg, "Пароль должен содержать не менее 8 символов.", "Смена пароля", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                        return;
                    }
                    if (txtNew.Text != txtConf.Text)
                    {
                        MessageBox.Show(dlg, "Пароли не совпадают.", "Смена пароля", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                        return;
                    }
                    var res = UserService.AdminSetPassword(user.Id, txtNew.Text, chkClearState.Checked);
                    if (!res.Success)
                    {
                        MessageBox.Show(dlg, res.Error ?? "Не удалось сменить пароль.", "Ошибка", MessageBoxButtons.OK, MessageBoxIcon.Error);
                        return;
                    }
                    MessageBox.Show(dlg, "Пароль успешно изменён для " + user.Email + ".\nАктивные сессии пользователя завершены.", "Смена пароля", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    dlg.DialogResult = DialogResult.OK;
                    dlg.Close();
                };

                dlg.Controls.AddRange(new Control[] { lblUser, lblNew, txtNew, lblConf, txtConf, chkShow, chkClearState, btnOk, btnCancel });
                dlg.AcceptButton = btnOk;
                dlg.CancelButton = btnCancel;
                if (dlg.ShowDialog(this) == DialogResult.OK)
                    RefreshAuthUsersList();
            }
        }

        private void LayoutAuthTab()
        {
            if (tabPage5 == null) return;
            int pad = 10;
            int availW = tabPage5.ClientSize.Width;
            int availH = tabPage5.ClientSize.Height;
            if (availW < 100 || availH < 100) return;

            int topY = 8;
            foreach (Control c in tabPage5.Controls)
            {
                if (c is Label lbl && lbl.Tag == null && lbl != label24 && lbl != label28 && lbl != label30 && lbl != label31 && lbl != labelFirewallBlocked && lbl != statGoodLogins && lbl != statWrongLogins && lbl != statBannedClients && lbl != statFirewallBlocked)
                {
                    lbl.Anchor = AnchorStyles.Top | AnchorStyles.Left;
                    lbl.Left = pad;
                    lbl.Top = topY;
                    lbl.Width = Math.Max(200, availW - pad * 2);
                    lbl.Height = Math.Max(lbl.Height, 24);
                    topY = lbl.Bottom + 6;
                }
            }

            int rowY = Math.Max(topY, 34);
            int x = pad;
            if (authUserSearchLabel != null)
            {
                authUserSearchLabel.AutoSize = true;
                authUserSearchLabel.Left = x;
                authUserSearchLabel.Top = rowY + 4;
                x = authUserSearchLabel.Right + 6;
            }
            if (authUserSearchBox != null)
            {
                authUserSearchBox.Left = x;
                authUserSearchBox.Top = rowY + 1;
                authUserSearchBox.Width = Math.Max(140, Math.Min(260, availW - 460));
                x = authUserSearchBox.Right + 6;
            }
            if (authUserSearchBtn != null)
            {
                authUserSearchBtn.Left = x;
                authUserSearchBtn.Top = rowY;
                x = authUserSearchBtn.Right + 6;
            }
            if (authUserRefreshBtn != null)
            {
                authUserRefreshBtn.Left = x;
                authUserRefreshBtn.Top = rowY;
                x = authUserRefreshBtn.Right + 6;
            }
            if (authUserResetPassBtn != null)
            {
                authUserResetPassBtn.Left = x;
                authUserResetPassBtn.Top = rowY;
                x = authUserResetPassBtn.Right + 10;
            }
            if (authUserCountLabel != null)
            {
                authUserCountLabel.AutoSize = true;
                authUserCountLabel.Left = x;
                authUserCountLabel.Top = rowY + 4;
            }

            int gridTop = rowY + 34;
            int btnH = clearAuthorizedClients != null ? Math.Max(30, clearAuthorizedClients.Height) : 30;
            int btnTop = availH - btnH - pad;
            if (clearAuthorizedClients != null)
            {
                clearAuthorizedClients.Left = pad;
                clearAuthorizedClients.Top = btnTop;
                clearAuthorizedClients.Width = Math.Max(200, availW - pad * 2);
                clearAuthorizedClients.Height = btnH;
            }

            int statsY = btnTop - 24;
            int sx = pad;
            Control[] statPairs = { label28, statGoodLogins, label30, statWrongLogins, label31, statBannedClients, labelFirewallBlocked, statFirewallBlocked };
            for (int i = 0; i < statPairs.Length; i++)
            {
                Control sc = statPairs[i];
                if (sc == null) continue;
                sc.AutoSize = true;
                sc.Left = sx;
                sc.Top = statsY;
                sx = sc.Right + (i % 2 == 0 ? 4 : 18);
            }

            if (authUsersGrid != null)
            {
                authUsersGrid.Left = pad;
                authUsersGrid.Top = gridTop;
                authUsersGrid.Width = Math.Max(200, availW - pad * 2);
                authUsersGrid.Height = Math.Max(80, statsY - gridTop - 6);
            }
        }

        private void LayoutSecurityTab()
        {
            if (tabPageSecurity == null) return;
            int pad = 10;
            int avail = tabPageSecurity.ClientSize.Width;
            int w = Math.Max(560, avail - pad * 2);

            if (groupBoxHttps != null)
            {
                groupBoxHttps.Left = pad;
                groupBoxHttps.Width = w;
                int innerW = Math.Max(200, groupBoxHttps.ClientSize.Width - 20);
                if (httpsCertInfoLabel != null) httpsCertInfoLabel.Width = Math.Max(180, innerW - httpsCertInfoLabel.Left + 10);
                if (httpsSniNoteLabel != null) httpsSniNoteLabel.Width = Math.Max(180, innerW - httpsSniNoteLabel.Left + 10);
            }
            if (groupBoxFirewall != null)
            {
                groupBoxFirewall.Left = pad;
                groupBoxFirewall.Width = w;
                if (groupBoxHttps != null) groupBoxFirewall.Top = groupBoxHttps.Bottom + 8;
                int innerW = Math.Max(200, groupBoxFirewall.ClientSize.Width - 20);
                if (firewallStatusLabel != null) firewallStatusLabel.Width = Math.Max(180, innerW - firewallStatusLabel.Left + 10);
                if (firewallIpInput != null) firewallIpInput.Width = Math.Max(180, innerW - firewallIpInput.Left + 10);
            }
            if (httpsPortsReminderLabel != null)
            {
                httpsPortsReminderLabel.Left = pad;
                httpsPortsReminderLabel.Width = w;
                if (groupBoxFirewall != null) httpsPortsReminderLabel.Top = groupBoxFirewall.Bottom + 8;
            }
            var gbSmtp = tabPageSecurity.Controls["groupBoxSmtp"];
            if (gbSmtp != null)
            {
                gbSmtp.Left = pad;
                gbSmtp.Width = w;
                if (httpsPortsReminderLabel != null) gbSmtp.Top = httpsPortsReminderLabel.Bottom + 8;
            }
            var gbUploads = tabPageSecurity.Controls["groupBoxUploads"];
            if (gbUploads != null)
            {
                gbUploads.Left = pad;
                gbUploads.Width = w;
                if (gbSmtp != null) gbUploads.Top = gbSmtp.Bottom + 8;
            }
            var gbAutoFw = tabPageSecurity.Controls["groupBoxAutoFirewall"];
            if (gbAutoFw != null)
            {
                gbAutoFw.Left = pad;
                gbAutoFw.Width = w;
                if (gbUploads != null) gbAutoFw.Top = gbUploads.Bottom + 8;
            }
        }

        private void BuildSmtpAndUploadsControls()
        {
            if (tabPageSecurity == null || tabPageSecurity.Controls["groupBoxSmtp"] != null)
                return;

            // Keep Security tab cleanly vertically scrollable with explicit widths (no Anchor collapse)
            tabPageSecurity.AutoScroll = true;
            if (groupBoxHttps != null) groupBoxHttps.Anchor = AnchorStyles.Top | AnchorStyles.Left;
            if (groupBoxFirewall != null) groupBoxFirewall.Anchor = AnchorStyles.Top | AnchorStyles.Left;
            if (firewallIpInput != null) firewallIpInput.Anchor = AnchorStyles.Top | AnchorStyles.Left;
            if (httpsPortsReminderLabel != null) httpsPortsReminderLabel.Anchor = AnchorStyles.Top | AnchorStyles.Left;
            if (loadBlacklistButton != null)
                loadBlacklistButton.Text = "Загрузить список...";

            int left = 10;
            int width = Math.Max(560, tabPageSecurity.ClientSize.Width - 24);
            int topY = httpsPortsReminderLabel != null ? httpsPortsReminderLabel.Bottom + 10 : 420;

            var gbSmtp = new GroupBox
            {
                Name = "groupBoxSmtp",
                Text = "SMTP (авторизация / подтверждение email / восстановление пароля)",
                Location = new Point(left, topY),
                Size = new Size(width, 140),
                Anchor = AnchorStyles.Top | AnchorStyles.Left
            };

            var lblHost = new Label { Text = "Сервер:", Location = new Point(10, 26), Size = new Size(62, 20) };
            smtpHostBox = new TextBox { Location = new Point(74, 23), Size = new Size(170, 23) };
            var lblPort = new Label { Text = "Порт:", Location = new Point(254, 26), Size = new Size(44, 20) };
            smtpPortBox = new NumericUpDown { Location = new Point(300, 23), Size = new Size(65, 23), Minimum = 1, Maximum = 65535, Value = 587 };
            smtpSslBox = new CheckBox { Text = "SSL/TLS", Location = new Point(376, 25), AutoSize = true, Checked = true };

            var lblUser = new Label { Text = "Логин:", Location = new Point(10, 58), Size = new Size(62, 20) };
            smtpUserBox = new TextBox { Location = new Point(74, 55), Size = new Size(170, 23) };
            var lblPass = new Label { Text = "Пароль:", Location = new Point(254, 58), Size = new Size(56, 20) };
            smtpPassBox = new TextBox { Location = new Point(312, 55), Size = new Size(160, 23), UseSystemPasswordChar = true };

            var lblFrom = new Label { Text = "От (From):", Location = new Point(10, 90), Size = new Size(64, 20) };
            smtpFromBox = new TextBox { Location = new Point(74, 87), Size = new Size(210, 23) };
            var btnTestSmtp = new Button { Text = "Проверить SMTP", Location = new Point(300, 84), Size = new Size(150, 28) };
            btnTestSmtp.Click += TestSmtpButton_Click;

            gbSmtp.Controls.AddRange(new Control[]
            {
                lblHost, smtpHostBox, lblPort, smtpPortBox, smtpSslBox,
                lblUser, smtpUserBox, lblPass, smtpPassBox,
                lblFrom, smtpFromBox, btnTestSmtp
            });

            var gbUploads = new GroupBox
            {
                Name = "groupBoxUploads",
                Text = "Загруженные книги (очередь обработки не-FB2)",
                Location = new Point(left, topY + 148),
                Size = new Size(width, 64),
                Anchor = AnchorStyles.Top | AnchorStyles.Left
            };
            uploadsPendingLabel = new Label
            {
                Location = new Point(12, 24),
                Size = new Size(280, 22),
                Text = "Ожидают обработки: 0"
            };
            var btnOpenUploads = new Button
            {
                Text = "Открыть папку загрузок",
                Location = new Point(300, 19),
                Size = new Size(180, 28)
            };
            btnOpenUploads.Click += (s, e) =>
            {
                try
                {
                    UploadHandler.EnsureDirectories();
                    Process.Start("explorer.exe", "\"" + UploadHandler.PendingDirectory + "\"");
                }
                catch (Exception ex) { MessageBox.Show(ex.Message, "FatCatOPDS", MessageBoxButtons.OK, MessageBoxIcon.Error); }
            };
            gbUploads.Controls.AddRange(new Control[] { uploadsPendingLabel, btnOpenUploads });

            var gbAutoFw = new GroupBox
            {
                Name = "groupBoxAutoFirewall",
                Text = "Автоматический Firewall (атаки, боты и проверка IP)",
                Location = new Point(left, topY + 220),
                Size = new Size(width, 96),
                Anchor = AnchorStyles.Top | AnchorStyles.Left
            };
            var chkAutoBan = new CheckBox
            {
                Text = "Автобан по деструктивным запросам и ботам (wp/php/.env/PetalBot/...)",
                Location = new Point(12, 24),
                AutoSize = true,
                Checked = Settings.Default.FirewallAutoBanExploits
            };
            chkAutoBan.CheckedChanged += (s, e) =>
            {
                Settings.Default.FirewallAutoBanExploits = chkAutoBan.Checked;
                Settings.Default.Save();
            };
            var chkHtmlWeb = new CheckBox
            {
                Text = "Проверять новые IP через AbuseIPDB (score ≥ 50)",
                Location = new Point(12, 54),
                AutoSize = true,
                Checked = Settings.Default.FirewallHtmlWebEnabled
            };
            var lblApiKey = new Label
            {
                Text = "API key:",
                Location = new Point(295, 56),
                AutoSize = true
            };
            var txtApiKey = new TextBox
            {
                Location = new Point(352, 53),
                Size = new Size(210, 23),
                UseSystemPasswordChar = true,
                Text = CertificateStore.UnprotectString(Settings.Default.FirewallHtmlWebApiKey)
            };
            chkHtmlWeb.CheckedChanged += (s, e) =>
            {
                Settings.Default.FirewallHtmlWebEnabled = chkHtmlWeb.Checked;
                Settings.Default.Save();
            };
            txtApiKey.TextChanged += (s, e) =>
            {
                Settings.Default.FirewallHtmlWebApiKey = string.IsNullOrWhiteSpace(txtApiKey.Text)
                    ? string.Empty
                    : CertificateStore.ProtectString(txtApiKey.Text.Trim());
                Settings.Default.Save();
            };
            gbAutoFw.Controls.AddRange(new Control[] { chkAutoBan, chkHtmlWeb, lblApiKey, txtApiKey });

            tabPageSecurity.Controls.Add(gbSmtp);
            tabPageSecurity.Controls.Add(gbUploads);
            tabPageSecurity.Controls.Add(gbAutoFw);
            LayoutSecurityTab();

            initializingSmtpControls = true;
            try
            {
                smtpHostBox.Text = Settings.Default.SmtpHost ?? string.Empty;
                smtpPortBox.Value = ClampPort(Settings.Default.SmtpPort, 587);
                smtpSslBox.Checked = Settings.Default.SmtpUseSsl;
                smtpUserBox.Text = Settings.Default.SmtpUser ?? string.Empty;
                smtpPassBox.Text = CertificateStore.UnprotectString(Settings.Default.SmtpPassword);
                smtpFromBox.Text = Settings.Default.SmtpFrom ?? string.Empty;
            }
            finally { initializingSmtpControls = false; }

            smtpHostBox.TextChanged += SmtpSettings_Changed;
            smtpPortBox.ValueChanged += SmtpSettings_Changed;
            smtpSslBox.CheckedChanged += SmtpSettings_Changed;
            smtpUserBox.TextChanged += SmtpSettings_Changed;
            smtpPassBox.TextChanged += SmtpSettings_Changed;
            smtpFromBox.TextChanged += SmtpSettings_Changed;

            RefreshPendingUploadsCount();
        }

        private void SmtpSettings_Changed(object sender, EventArgs e)
        {
            if (initializingSmtpControls) return;
            Settings.Default.SmtpHost = smtpHostBox.Text.Trim();
            Settings.Default.SmtpPort = (int)smtpPortBox.Value;
            Settings.Default.SmtpUseSsl = smtpSslBox.Checked;
            Settings.Default.SmtpUser = smtpUserBox.Text.Trim();
            Settings.Default.SmtpPassword = CertificateStore.ProtectString(smtpPassBox.Text);
            Settings.Default.SmtpFrom = smtpFromBox.Text.Trim();
            Settings.Default.Save();
        }

        private void TestSmtpButton_Click(object sender, EventArgs e)
        {
            SmtpSettings_Changed(sender, e);
            SmtpSettings cfg = SmtpSettings.FromAppSettings();
            string to = cfg.GetEffectiveFrom();
            string err;
            if (SmtpMailer.SendEmail(cfg, to, "FatCatOPDS — тест SMTP", "SMTP настроен успешно! (@Rid_Streenger)", out err))
                MessageBox.Show("Тестовое письмо отправлено на " + to, "FatCatOPDS", MessageBoxButtons.OK, MessageBoxIcon.Information);
            else
                MessageBox.Show("Ошибка SMTP: " + err, "FatCatOPDS", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }

        private void RefreshPendingUploadsCount()
        {
            if (uploadsPendingLabel == null) return;
            try
            {
                int count = UserService.Repository.CountPendingUploads();
                uploadsPendingLabel.Text = "Ожидают обработки (не-FB2): " + count;
            }
            catch { }
        }
    }
}
