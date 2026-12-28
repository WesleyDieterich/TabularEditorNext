using System;
using System.Data.SqlClient;
using System.Drawing;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Identity.Client;
using TabularEditor.UIServices;

namespace TabularEditor.UI.Dialogs
{
    public sealed class UpdateTableSchemaConnectionDialog : Form
    {
        // Microsoft first-party Azure CLI public client ID for Entra ID interactive SQL login.
        private const string EntraPublicClientId = "04b07795-8ddb-461a-bbee-02f9e1bf7b46";
        private const string EntraAuthority = "https://login.microsoftonline.com/organizations";
        private const string EntraRedirectUri = "http://localhost";
        private static readonly string[] SqlScopes = { "https://database.windows.net/.default" };

        private readonly Label lblContext;
        private readonly TextBox txtServer;
        private readonly TextBox txtDatabase;
        private readonly ComboBox cmbAuthMode;
        private readonly TableLayoutPanel pnlSqlCredentials;
        private readonly TextBox txtUser;
        private readonly TextBox txtPassword;
        private readonly ModernCheckBox chkTrustCert;
        private readonly ModernCheckBox chkRememberSession;
        private readonly TextBox txtSqlQuery;
        private readonly Panel pnlStatusBanner;
        private readonly Label lblStatus;
        private readonly ModernButton btnTest;
        private readonly ModernButton btnOk;
        private readonly ModernButton btnCancel;
        private readonly Panel footerPanel;

        private string acquiredAccessToken;

        public SqlConnectionSettings ConnectionSettings => new SqlConnectionSettings
        {
            Server = txtServer.Text.Trim(),
            Database = txtDatabase.Text.Trim(),
            AuthMode = SelectedAuthMode,
            Username = txtUser.Text.Trim(),
            Password = txtPassword.Text,
            AccessToken = acquiredAccessToken,
            Encrypt = true,
            TrustServerCertificate = chkTrustCert.Checked
        };

        public string SqlQuery => txtSqlQuery.Text.Trim();
        public bool RememberForSession => chkRememberSession.Checked;

        private SqlAuthMode SelectedAuthMode
        {
            get
            {
                switch (cmbAuthMode.SelectedIndex)
                {
                    case 1: return SqlAuthMode.SqlServerLogin;
                    case 2: return SqlAuthMode.EntraIdInteractive;
                    default: return SqlAuthMode.WindowsIntegrated;
                }
            }
        }

        public UpdateTableSchemaConnectionDialog(
            string tableName,
            string initialServer,
            string initialDatabase,
            string initialSqlQuery,
            SqlConnectionSettings existingSettings = null,
            string hintMessage = null)
        {
            Text = "Update Table Schema - SQL Server Connection";
            FormBorderStyle = FormBorderStyle.Sizable;
            StartPosition = FormStartPosition.CenterParent;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;
            ShowIcon = false;
            MinimumSize = new Size(560, 440);
            ClientSize = new Size(640, 500);
            Font = FormMain.CreateWorkspaceFont("Segoe UI", "Segoe UI", 9f);

            int pad = AppTheme.DialogPadding;

            // Root content layout (everything above footer)
            var root = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 5,
                Padding = new Padding(pad, 16, pad, 12)
            };
            root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize)); // 0: Context intro
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize)); // 1: Form fields grid
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize)); // 2: SQL Query label
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100f)); // 3: SQL Query box
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize)); // 4: Inline status banner

            lblContext = new Label
            {
                AutoSize = true,
                Dock = DockStyle.Fill,
                Margin = new Padding(0, 0, 0, 12),
                Text = string.IsNullOrWhiteSpace(hintMessage)
                    ? $"Connect to SQL Server to inspect the source schema for table '{tableName}'."
                    : hintMessage
            };

            // Form fields grid (2 columns: label | control)
            var fieldsGrid = new TableLayoutPanel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                ColumnCount = 2,
                Margin = new Padding(0, 0, 0, 10)
            };
            fieldsGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 110f));
            fieldsGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));

            Label MakeFieldLabel(string text) => new Label
            {
                Text = text,
                AutoSize = true,
                Anchor = AnchorStyles.Left,
                Margin = new Padding(0, 6, 8, 6)
            };

            txtServer = new TextBox
            {
                Dock = DockStyle.Fill,
                Margin = new Padding(0, 3, 0, 3),
                Text = existingSettings?.Server ?? initialServer ?? string.Empty
            };

            txtDatabase = new TextBox
            {
                Dock = DockStyle.Fill,
                Margin = new Padding(0, 3, 0, 3),
                Text = existingSettings?.Database ?? initialDatabase ?? string.Empty
            };

            cmbAuthMode = new ComboBox
            {
                Dock = DockStyle.Fill,
                Margin = new Padding(0, 3, 0, 3),
                DropDownStyle = ComboBoxStyle.DropDownList
            };
            cmbAuthMode.Items.AddRange(new object[]
            {
                "Windows Authentication (Integrated Security)",
                "SQL Server Authentication",
                "Microsoft Entra ID - Interactive (Azure SQL / Fabric)"
            });

            fieldsGrid.RowCount = 5;
            fieldsGrid.Controls.Add(MakeFieldLabel("Server:"), 0, 0);
            fieldsGrid.Controls.Add(txtServer, 1, 0);

            fieldsGrid.Controls.Add(MakeFieldLabel("Database:"), 0, 1);
            fieldsGrid.Controls.Add(txtDatabase, 1, 1);

            fieldsGrid.Controls.Add(MakeFieldLabel("Authentication:"), 0, 2);
            fieldsGrid.Controls.Add(cmbAuthMode, 1, 2);

            // SQL Server credentials sub-row (only visible when SQL Server Auth is selected)
            pnlSqlCredentials = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                ColumnCount = 4,
                RowCount = 1,
                Margin = new Padding(0, 2, 0, 2)
            };
            pnlSqlCredentials.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            pnlSqlCredentials.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50f));
            pnlSqlCredentials.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            pnlSqlCredentials.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50f));

            txtUser = new TextBox
            {
                Dock = DockStyle.Fill,
                Margin = new Padding(0, 3, 12, 3),
                Text = existingSettings?.Username ?? string.Empty
            };
            txtPassword = new TextBox
            {
                Dock = DockStyle.Fill,
                Margin = new Padding(0, 3, 0, 3),
                UseSystemPasswordChar = true,
                Text = existingSettings?.Password ?? string.Empty
            };

            pnlSqlCredentials.Controls.Add(new Label { Text = "User ID:", AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(0, 6, 8, 6) }, 0, 0);
            pnlSqlCredentials.Controls.Add(txtUser, 1, 0);
            pnlSqlCredentials.Controls.Add(new Label { Text = "Password:", AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(0, 6, 8, 6) }, 2, 0);
            pnlSqlCredentials.Controls.Add(txtPassword, 3, 0);

            fieldsGrid.Controls.Add(pnlSqlCredentials, 0, 3);
            fieldsGrid.SetColumnSpan(pnlSqlCredentials, 2);

            // Checkboxes row
            var checksFlow = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                WrapContents = true,
                Margin = new Padding(0, 4, 0, 0)
            };
            chkTrustCert = new ModernCheckBox
            {
                Text = "Trust server certificate",
                AutoSize = true,
                Margin = new Padding(0, 2, 20, 2),
                Checked = existingSettings?.TrustServerCertificate ?? true
            };
            chkRememberSession = new ModernCheckBox
            {
                Text = "Remember credentials for this session",
                AutoSize = true,
                Margin = new Padding(0, 2, 0, 2),
                Checked = true
            };
            checksFlow.Controls.Add(chkTrustCert);
            checksFlow.Controls.Add(chkRememberSession);

            fieldsGrid.Controls.Add(new Panel { Size = new Size(1, 1) }, 0, 4);
            fieldsGrid.Controls.Add(checksFlow, 1, 4);

            // SQL Query section
            var lblSql = new Label
            {
                Text = "SQL Query (executed with SchemaOnly — no data rows are fetched):",
                AutoSize = true,
                Margin = new Padding(0, 2, 0, 6)
            };

            txtSqlQuery = new TextBox
            {
                Dock = DockStyle.Fill,
                Multiline = true,
                AcceptsReturn = true,
                ScrollBars = ScrollBars.Both,
                WordWrap = false,
                Font = AppTheme.CreateCodeFont(9.5f),
                Margin = new Padding(0, 0, 0, 8),
                Text = initialSqlQuery ?? string.Empty
            };
            DialogTheme.EnsureScrollBarTheme(txtSqlQuery);

            // Inline status banner (hidden until needed)
            pnlStatusBanner = new Panel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                Padding = new Padding(10, 6, 10, 6),
                Margin = new Padding(0, 0, 0, 2),
                Visible = false
            };
            lblStatus = new Label
            {
                AutoSize = true,
                Dock = DockStyle.Fill,
                MaximumSize = new Size(580, 0)
            };
            pnlStatusBanner.Controls.Add(lblStatus);

            root.Controls.Add(lblContext, 0, 0);
            root.Controls.Add(fieldsGrid, 0, 1);
            root.Controls.Add(lblSql, 0, 2);
            root.Controls.Add(txtSqlQuery, 0, 3);
            root.Controls.Add(pnlStatusBanner, 0, 4);

            // Footer panel (left: Test Connection, right: Cancel + Check Schema)
            footerPanel = new Panel
            {
                Dock = DockStyle.Bottom,
                Height = 54,
                Padding = new Padding(pad, 10, pad, 10)
            };

            btnTest = new ModernButton("Test Connection", primary: false)
            {
                Width = 132,
                Height = AppTheme.InputHeight,
                Dock = DockStyle.Left
            };

            var rightButtons = new FlowLayoutPanel
            {
                Dock = DockStyle.Right,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                FlowDirection = FlowDirection.RightToLeft,
                WrapContents = false,
                Margin = Padding.Empty,
                Padding = Padding.Empty
            };

            btnCancel = new ModernButton("Cancel", primary: false)
            {
                Width = 88,
                Height = AppTheme.InputHeight,
                Margin = new Padding(8, 0, 0, 0),
                DialogResult = DialogResult.Cancel
            };

            btnOk = new ModernButton("Check Schema", primary: true)
            {
                Width = 118,
                Height = AppTheme.InputHeight,
                Margin = Padding.Empty
            };

            rightButtons.Controls.Add(btnCancel);
            rightButtons.Controls.Add(btnOk);

            footerPanel.Controls.Add(rightButtons);
            footerPanel.Controls.Add(btnTest);

            // Add Fill control BEFORE Bottom dock control so WinForms docks them cleanly
            Controls.Add(root);
            Controls.Add(footerPanel);

            AcceptButton = btnOk;
            CancelButton = btnCancel;

            cmbAuthMode.SelectedIndexChanged += (s, e) => UpdateAuthFields();
            btnTest.Click += async (s, e) => await TestConnectionAsync();
            btnOk.Click += async (s, e) => await ConfirmAsync();

            if (existingSettings != null)
            {
                acquiredAccessToken = existingSettings.AccessToken;
                cmbAuthMode.SelectedIndex = (int)existingSettings.AuthMode;
            }
            else if (IsCloudSqlEndpoint(initialServer))
            {
                cmbAuthMode.SelectedIndex = (int)SqlAuthMode.EntraIdInteractive;
            }
            else
            {
                cmbAuthMode.SelectedIndex = (int)SqlAuthMode.WindowsIntegrated;
            }
            UpdateAuthFields();

            ApplyDialogStyling(root, fieldsGrid, pnlSqlCredentials, checksFlow, rightButtons);
        }

        private static bool IsCloudSqlEndpoint(string server)
        {
            if (string.IsNullOrWhiteSpace(server)) return false;
            var s = server.Trim().ToLowerInvariant();
            return s.Contains(".fabric.microsoft.com") ||
                   s.Contains(".database.windows.net") ||
                   s.Contains(".sql.azuresynapse.net");
        }

        private void ApplyDialogStyling(Control root, Control fieldsGrid, Control sqlCreds, Control checksFlow, Control rightButtons)
        {
            DialogTheme.Apply(this);
            AppTheme.ApplyDialogFooter(footerPanel);

            if (!SystemInformation.HighContrast)
            {
                var bg = AppTheme.ElevatedBackColor;
                BackColor = bg;
                foreach (var c in new[] { root, fieldsGrid, sqlCreds, checksFlow })
                {
                    if (c != null) c.BackColor = Color.Transparent;
                }
                MakeLabelsAndCheckboxesTransparent(this);
                txtSqlQuery.BackColor = AppTheme.EditorBackColor;
                txtSqlQuery.ForeColor = AppTheme.TextPrimaryColor;
            }

            // ModernButton paints rounded corners against Parent.BackColor, so rightButtons must match footerPanel.BackColor
            if (rightButtons != null)
                rightButtons.BackColor = footerPanel.BackColor;

            btnTest.ApplyTheme();
            btnOk.ApplyTheme();
            btnCancel.ApplyTheme();
        }

        private void MakeLabelsAndCheckboxesTransparent(Control parent)
        {
            foreach (Control child in parent.Controls)
            {
                if (child == pnlStatusBanner || child == footerPanel) continue;

                if (child is Label || child is CheckBox)
                {
                    child.BackColor = Color.Transparent;
                    child.ForeColor = child == lblContext ? AppTheme.TextSecondaryColor : AppTheme.TextPrimaryColor;
                }
                else if (child is Panel || child is TableLayoutPanel || child is FlowLayoutPanel)
                {
                    child.BackColor = Color.Transparent;
                    MakeLabelsAndCheckboxesTransparent(child);
                }
            }
        }

        private void UpdateAuthFields()
        {
            bool isSqlLogin = SelectedAuthMode == SqlAuthMode.SqlServerLogin;
            pnlSqlCredentials.Visible = isSqlLogin;
            if (SelectedAuthMode != SqlAuthMode.EntraIdInteractive)
            {
                acquiredAccessToken = null;
            }
        }

        private void ShowStatus(string message, StatusTone tone)
        {
            if (string.IsNullOrWhiteSpace(message))
            {
                pnlStatusBanner.Visible = false;
                lblStatus.Text = string.Empty;
                return;
            }

            lblStatus.Text = message;
            DialogTheme.StyleBanner(pnlStatusBanner, lblStatus, tone);
            pnlStatusBanner.Visible = true;
        }

        private bool ValidateInputs(bool requireQuery)
        {
            if (string.IsNullOrWhiteSpace(txtServer.Text))
            {
                ShowStatus("Please enter a SQL Server name.", StatusTone.Warning);
                txtServer.Focus();
                return false;
            }

            if (string.IsNullOrWhiteSpace(txtDatabase.Text))
            {
                ShowStatus("Please enter a database name.", StatusTone.Warning);
                txtDatabase.Focus();
                return false;
            }

            if (SelectedAuthMode == SqlAuthMode.SqlServerLogin && string.IsNullOrWhiteSpace(txtUser.Text))
            {
                ShowStatus("Please enter a SQL Server User ID.", StatusTone.Warning);
                txtUser.Focus();
                return false;
            }

            if (requireQuery && string.IsNullOrWhiteSpace(txtSqlQuery.Text))
            {
                ShowStatus("Please enter a SQL query (e.g. SELECT * FROM [dbo].[MyTable]).", StatusTone.Warning);
                txtSqlQuery.Focus();
                return false;
            }

            return true;
        }

        private async Task<bool> EnsureEntraTokenAsync()
        {
            if (SelectedAuthMode != SqlAuthMode.EntraIdInteractive)
            {
                acquiredAccessToken = null;
                return true;
            }

            if (!string.IsNullOrWhiteSpace(acquiredAccessToken))
                return true;

            try
            {
                ShowStatus("Signing in with Microsoft Entra ID...", StatusTone.Info);
                var pca = PublicClientApplicationBuilder
                    .Create(EntraPublicClientId)
                    .WithAuthority(EntraAuthority)
                    .WithRedirectUri(EntraRedirectUri)
                    .Build();

                var authResult = await pca.AcquireTokenInteractive(SqlScopes)
                    .WithUseEmbeddedWebView(false)
                    .WithPrompt(Prompt.SelectAccount)
                    .ExecuteAsync();

                acquiredAccessToken = authResult.AccessToken;
                return true;
            }
            catch (Exception ex)
            {
                ShowStatus("Entra ID sign-in failed: " + ex.Message, StatusTone.Error);
                return false;
            }
        }

        private async Task TestConnectionAsync()
        {
            if (!ValidateInputs(requireQuery: false)) return;

            SetBusy(true);
            try
            {
                if (!await EnsureEntraTokenAsync()) return;

                var settings = ConnectionSettings;
                ShowStatus("Testing SQL Server connection...", StatusTone.Info);

                string error = await Task.Run(() =>
                {
                    try
                    {
                        using (var conn = new SqlConnection(settings.BuildConnectionString()))
                        {
                            if (settings.AuthMode == SqlAuthMode.EntraIdInteractive && !string.IsNullOrWhiteSpace(settings.AccessToken))
                                conn.AccessToken = settings.AccessToken;
                            conn.Open();
                        }
                        return null;
                    }
                    catch (Exception ex)
                    {
                        return ex.Message;
                    }
                });

                if (error == null)
                {
                    ShowStatus("Connection succeeded. Click \"Check Schema\" to inspect table columns.", StatusTone.Success);
                    AppMessageBox.Show("Test connection succeeded.", "Test Connection", MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
                else
                {
                    if (SelectedAuthMode == SqlAuthMode.EntraIdInteractive) acquiredAccessToken = null;
                    ShowStatus("Connection failed: " + error, StatusTone.Error);
                }
            }
            finally
            {
                SetBusy(false);
            }
        }

        private async Task ConfirmAsync()
        {
            if (!ValidateInputs(requireQuery: true)) return;

            SetBusy(true);
            try
            {
                if (!await EnsureEntraTokenAsync()) return;
                DialogResult = DialogResult.OK;
                Close();
            }
            finally
            {
                SetBusy(false);
            }
        }

        private void SetBusy(bool busy)
        {
            btnTest.Enabled = !busy;
            btnOk.Enabled = !busy;
            UseWaitCursor = busy;
        }
    }
}
