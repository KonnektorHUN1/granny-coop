using System;
using System.Drawing;
using System.IO;
using System.Threading;
using System.Windows.Forms;

namespace GrannyCoop.Setup
{
    /// <summary>
    /// The form the player sees: one folder, one button. Hosting and joining are
    /// done in the game's own Co-op menu (Steam invites or IP), so nothing about
    /// roles is asked here. The work runs on a background thread; every log line
    /// comes back to the UI through BeginInvoke.
    /// </summary>
    internal sealed class SetupForm : Form
    {
        private readonly Options _opt;
        private readonly TextBox _dir = new TextBox();
        private readonly Button _install = new Button { Text = "Install" };
        private readonly ProgressBar _bar = new ProgressBar();
        private readonly Label _status = new Label();
        private readonly RichTextBox _log = new RichTextBox();
        private readonly string _logPath = Log.NewPath();
        private bool _busy;

        public SetupForm(Options opt)
        {
            _opt = opt;
            Text = "Granny Co-op Setup " + Installer.Version;
            ClientSize = new Size(660, 540);
            MinimumSize = new Size(620, 480);
            StartPosition = FormStartPosition.CenterScreen;
            Font = new Font("Segoe UI", 9f);
            AutoScaleMode = AutoScaleMode.Font;

            BuildLayout();

            string detected = SteamLocator.FindGranny();
            if (detected != null)
            {
                _dir.Text = detected;
                AppendLog("Game found automatically: " + detected);
            }
            else if (!string.IsNullOrEmpty(opt.InstallDir))
            {
                _dir.Text = opt.InstallDir;
            }
            else
            {
                AppendLog("Could not find the Steam folder automatically - click \"Browse...\".");
            }
            AppendLog("This installs MelonLoader " + Installer.LoaderVersion + ", the .NET 6 runtime (if missing) and the mod.");
            AppendLog("You can change the game folder. Close the game before installing.");
            AppendLog("After installing, start Granny from Steam and press Play: the co-op lobby is on the Options page.");
        }

        private void BuildLayout()
        {
            var lblDir = new Label { Text = "Game folder (where Granny.exe is):", AutoSize = true, Location = new Point(12, 12) };
            _dir.Location = new Point(12, 32);
            _dir.Width = 400;
            _dir.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;

            var browse = new Button { Text = "Browse...", Location = new Point(420, 30), Size = new Size(100, 26) };
            browse.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            browse.Click += (s, e) => Browse();

            var find = new Button { Text = "Find game", Location = new Point(526, 30), Size = new Size(122, 26) };
            find.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            find.Click += (s, e) => AutoFind();

            _install.Location = new Point(12, 70);
            _install.Size = new Size(200, 34);
            _install.Click += (s, e) => StartInstall();

            _bar.Location = new Point(12, 114);
            _bar.Size = new Size(636, 18);
            _bar.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;

            _status.Location = new Point(12, 138);
            _status.Size = new Size(636, 34);
            _status.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            _status.Text = "Ready to install.";

            _log.Location = new Point(12, 178);
            _log.Size = new Size(636, 350);
            _log.Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;
            _log.ReadOnly = true;
            _log.BackColor = Color.White;
            _log.Font = new Font("Consolas", 8.5f);
            _log.WordWrap = false;

            Controls.AddRange(new Control[] { lblDir, _dir, browse, find, _install, _bar, _status, _log });
        }

        private void Browse()
        {
            using (var dlg = new FolderBrowserDialog())
            {
                dlg.Description = "Choose the folder that contains Granny.exe";
                dlg.ShowNewFolderButton = false;
                if (Directory.Exists(_dir.Text)) dlg.SelectedPath = _dir.Text;
                if (dlg.ShowDialog(this) == DialogResult.OK) _dir.Text = dlg.SelectedPath;
            }
        }

        private void AutoFind()
        {
            string found = SteamLocator.FindGranny();
            if (found != null)
            {
                _dir.Text = found;
                AppendLog("Found: " + found);
            }
            else
            {
                MessageBox.Show(this,
                    "Could not find an installed Granny through Steam.\n" +
                    "Click \"Browse...\" and choose the folder yourself.",
                    "Granny Co-op", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
        }

        private void StartInstall()
        {
            if (_busy) return;
            string dir = _dir.Text.Trim();
            if (dir.Length == 0)
            {
                MessageBox.Show(this, "Choose the game folder.", "Granny Co-op",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            if (!File.Exists(Path.Combine(dir, "Granny.exe")))
            {
                MessageBox.Show(this, "Granny.exe is not in this folder.", "Granny Co-op",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            var o = new Options { InstallDir = dir, Force = _opt.Force };

            _busy = true;
            _install.Enabled = false;
            _bar.Style = ProgressBarStyle.Marquee;
            _bar.MarqueeAnimationSpeed = 30;
            _status.Text = "Installing...";
            AppendLog(string.Empty);
            AppendLog("=== installing into " + dir + " ===");

            int result = -1;
            var worker = new Thread(() =>
            {
                try
                {
                    result = Installer.Run(o, line =>
                    {
                        Log.Write(_logPath, line);
                        try { BeginInvoke(new Action(() => AppendLog(line))); } catch { }
                    },
                    percent => { try { BeginInvoke(new Action(() => StepUI(percent))); } catch { } });
                }
                catch (Exception e)
                {
                    Log.Write(_logPath, "ERROR " + e);
                    try { BeginInvoke(new Action(() => AppendLog("ERROR: " + e.Message))); } catch { }
                    result = 5;
                }
                finally
                {
                    try { BeginInvoke(new Action(() => Finish(result))); } catch { }
                }
            });
            worker.IsBackground = true;
            worker.Start();
        }

        private void StepUI(int percent)
        {
            if (percent >= 100) return;
            _bar.Style = ProgressBarStyle.Continuous;
            _bar.Value = Math.Max(0, Math.Min(100, percent));
            _status.Text = "Installing... " + percent + "%";
        }

        private void Finish(int result)
        {
            _busy = false;
            _install.Enabled = true;
            _bar.Style = ProgressBarStyle.Continuous;
            _bar.Value = 100;

            string message;
            switch (result)
            {
                case 0:
                    message = "Done. Start Granny from Steam.\n\n" +
                              "Press Play: on the Options page click INVITE FRIENDS (Steam),\n" +
                              "or use HOST BY IP / JOIN (UDP port 47777).";
                    _status.Text = "Installed. Start the game from Steam.";
                    break;
                case 6:
                    message = "The files are installed, but the .NET 6 runtime did not install.\n" +
                              "The mod will not load without it. The installer left the file in %TEMP%\\GrannyCoop-Setup -\n" +
                              "run it yourself or install the .NET 6 Desktop Runtime from Microsoft.";
                    _status.Text = ".NET 6 runtime needed (see the log).";
                    break;
                case 3:
                    message = "This Granny version is not the one the mod was tested on.\n" +
                              "It needs the Steam version, buildid 26572705 (v1.3.5).";
                    _status.Text = "Unknown game version.";
                    break;
                case 4:
                    message = "Granny is running. Close the game and click \"Install\" again.";
                    _status.Text = "The game is running.";
                    break;
                case 2:
                    message = "This folder does not look like an installed Granny.";
                    _status.Text = "Wrong folder.";
                    break;
                default:
                    message = "Install failed (code " + result + "). See the log for details.";
                    _status.Text = "Error.";
                    break;
            }

            message += "\n\nLog: " + _logPath;
            MessageBox.Show(this, message, "Granny Co-op",
                MessageBoxButtons.OK,
                result == 0 ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
        }

        private void AppendLog(string line)
        {
            _log.AppendText(line + "\r\n");
            _log.SelectionStart = _log.TextLength;
            _log.ScrollToCaret();
        }
    }
}
