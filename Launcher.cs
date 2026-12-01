using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Globalization;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Reflection;
using System.Text;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace WrathLauncher
{
    public sealed class Client
    {
        public string Name { get; set; }
        public string Path { get; set; }
        public override string ToString() { return Name; }
    }

    internal sealed class ClientStore
    {
        private readonly string directory;
        private readonly JavaScriptSerializer json = new JavaScriptSerializer();
        internal ClientStore(string directory) { this.directory = directory; }
        internal string SettingsPath { get { return System.IO.Path.Combine(directory, "clients.json"); } }

        internal List<Client> Read()
        {
            if (!File.Exists(SettingsPath)) return new List<Client>();
            var clients = json.Deserialize<List<Client>>(File.ReadAllText(SettingsPath));
            if (clients == null || clients.Any(c => c == null ||
                String.IsNullOrWhiteSpace(c.Name) || String.IsNullOrWhiteSpace(c.Path)) ||
                clients.Select(c => c.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != clients.Count)
                throw new InvalidDataException("clients.json contains an invalid client or duplicate name.");
            return clients;
        }

        internal void Write(List<Client> clients)
        {
            string temporary = SettingsPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temporary, json.Serialize(clients), new UTF8Encoding(false));
                if (File.Exists(SettingsPath)) File.Replace(temporary, SettingsPath, null);
                else File.Move(temporary, SettingsPath);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }

        internal string Resolve(string path)
        {
            return System.IO.Path.GetFullPath(System.IO.Path.Combine(directory, path));
        }

        internal string MakePortable(string path)
        {
            string full = Resolve(path);
            if (!String.Equals(System.IO.Path.GetPathRoot(full), System.IO.Path.GetPathRoot(directory), StringComparison.OrdinalIgnoreCase))
                return full;
            var here = new Uri(directory.TrimEnd('\\') + "\\");
            Uri relative = here.MakeRelativeUri(new Uri(full));
            return relative.IsAbsoluteUri ? full : Uri.UnescapeDataString(relative.ToString()).Replace('/', '\\');
        }

        internal string AddOnsFolder(Client client)
        {
            string folder = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(Resolve(client.Path)), "Interface", "AddOns");
            if (!Directory.Exists(folder)) throw new DirectoryNotFoundException("This client's AddOns folder was not found." + Environment.NewLine + folder);
            return folder;
        }

        internal Process Launch(Client client)
        {
            string executable = Resolve(client.Path);
            if (!String.Equals(System.IO.Path.GetFileName(executable), "Wow.exe", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Select an existing Wow.exe.");
            if (!File.Exists(executable)) throw new FileNotFoundException("WoW.exe could not be found. Edit this client's path.", executable);
            return Process.Start(new ProcessStartInfo(executable) {
                WorkingDirectory = System.IO.Path.GetDirectoryName(executable),
                UseShellExecute = false
            });
        }
    }

    internal sealed class RealmEndpoint
    {
        private static readonly Regex Directive = new Regex(
            @"^\s*set\s+realmlist\s+(?:""([^""]+)""|([^#;\s]+))\s*(?:(?:#|;|//).*)?$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        internal string Host;
        internal int Port;
        internal string Address
        {
            get { return (Host.Contains(":") ? "[" + Host + "]" : Host) + ":" + Port; }
        }

        internal static RealmEndpoint Read(string clientFolder)
        {
            string root = Path.Combine(clientFolder, "realmlist.wtf");
            if (File.Exists(root)) return ReadFile(root);

            string data = Path.Combine(clientFolder, "Data");
            if (!Directory.Exists(data)) return null;
            var endpoints = Directory.EnumerateDirectories(data)
                .Where(folder => Regex.IsMatch(Path.GetFileName(folder), @"^[a-zA-Z]{4}$"))
                .Select(folder => Path.Combine(folder, "realmlist.wtf"))
                .Where(File.Exists).Select(ReadFile).Where(endpoint => endpoint != null)
                .GroupBy(endpoint => endpoint.Address, StringComparer.OrdinalIgnoreCase)
                .Select(group => group.First()).Take(2).ToArray();
            if (endpoints.Length > 1)
                throw new InvalidDataException("The client's locale realmlists specify different servers.");
            return endpoints.FirstOrDefault();
        }

        private static RealmEndpoint ReadFile(string path)
        {
            RealmEndpoint endpoint = null;
            foreach (string line in File.ReadLines(path))
            {
                Match match = Directive.Match(line);
                if (match.Success) endpoint = Parse(match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value);
            }
            return endpoint;
        }

        internal static RealmEndpoint Parse(string value)
        {
            string host = value.Trim(), port = "3724";
            if (host.StartsWith("[", StringComparison.Ordinal))
            {
                int end = host.IndexOf(']');
                if (end < 0 || (end + 1 < host.Length && host[end + 1] != ':'))
                    throw new InvalidDataException("Invalid realmlist server address.");
                if (end + 1 < host.Length) port = host.Substring(end + 2);
                host = host.Substring(1, end - 1);
            }
            else
            {
                int colon = host.IndexOf(':');
                if (colon >= 0 && colon == host.LastIndexOf(':'))
                {
                    port = host.Substring(colon + 1);
                    host = host.Substring(0, colon);
                }
            }

            int number;
            if (Uri.CheckHostName(host) == UriHostNameType.Unknown ||
                !Int32.TryParse(port, NumberStyles.None, CultureInfo.InvariantCulture, out number) ||
                number < 1 || number > 65535)
                throw new InvalidDataException("Invalid realmlist server address or port.");
            return new RealmEndpoint { Host = host, Port = number };
        }

        internal async Task<bool> IsReachable()
        {
            using (var client = new TcpClient())
            {
                try
                {
                    Task connect = client.ConnectAsync(Host, Port);
                    if (await Task.WhenAny(connect, Task.Delay(2000)).ConfigureAwait(false) != connect)
                    {
                        connect.ContinueWith(task => { var error = task.Exception; },
                            TaskContinuationOptions.OnlyOnFaulted);
                        return false;
                    }
                    await connect.ConfigureAwait(false);
                    return true;
                }
                catch (SocketException) { return false; }
                catch (ArgumentException) { return false; }
            }
        }
    }

    internal sealed class RealmStatus
    {
        internal string Text;
        internal string Detail;
    }

    internal sealed class Artwork : Control
    {
        private Image image;
        internal Artwork()
        {
            DoubleBuffered = true;
            ResizeRedraw = true;
            using (Stream data = Assembly.GetExecutingAssembly().GetManifestResourceStream("Northrend.png"))
                if (data != null) using (Image loaded = Image.FromStream(data)) image = new Bitmap(loaded);
        }
        protected override void Dispose(bool disposing)
        {
            if (disposing && image != null) image.Dispose();
            base.Dispose(disposing);
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            if (Width < 1 || Height < 1) return;
            var g = e.Graphics;
            g.Clear(Color.FromArgb(18, 30, 45));
            if (image != null)
            {
                float scale = Math.Max((float)Width / image.Width, (float)Height / image.Height);
                float w = scale * image.Width, h = scale * image.Height;
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.DrawImage(image, new RectangleF((Width-w)/2, (Height-h)/2, w, h));
            }
            using (var shade = new LinearGradientBrush(ClientRectangle,
                   Color.FromArgb(12, 7, 14, 24), Color.FromArgb(220, 7, 14, 24), 90f))
                g.FillRectangle(shade, ClientRectangle);
            using (var title = new Font("Georgia", 25, FontStyle.Regular))
            using (var label = new Font("Segoe UI", 10))
            using (var gold = new SolidBrush(Color.FromArgb(237, 208, 144)))
            {
                g.DrawString("Wrath of the Lich King", title, Brushes.White, 21, Height - 92);
                g.DrawString("NORTHREND", label, gold, 24, Height - 46);
            }
        }
    }

    internal sealed class LauncherForm : Form
    {
        private static readonly Color Ink = Color.FromArgb(228, 233, 243);
        private static readonly Color Muted = Color.FromArgb(162, 177, 196);
        private static readonly Color Background = Color.FromArgb(14, 22, 34);
        private static readonly Color Field = Color.FromArgb(26, 38, 55);
        private static readonly Color Gold = Color.FromArgb(232, 197, 124);
        private readonly ClientStore store;
        private List<Client> clients;
        private readonly ListBox list = new ListBox();
        private readonly Label details = new Label();
        private readonly Label status = new Label();
        private readonly Button launch, edit, remove;
        private readonly System.Windows.Forms.Timer realmTimer = new System.Windows.Forms.Timer { Interval = 30000 };
        private Dictionary<Client, RealmStatus> realms = new Dictionary<Client, RealmStatus>();
        private bool checkingRealms;

        internal LauncherForm(ClientStore store)
        {
            this.store = store;
            clients = store.Read();
            Text = "WoW Launcher";
            Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(1020, 600);
            MinimumSize = new Size(900, 500);
            BackColor = Background;
            ForeColor = Ink;
            Font = new Font("Segoe UI", 10f);
            AutoScaleMode = AutoScaleMode.Dpi;

            var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1 };
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 385));
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            var side = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(22), ColumnCount = 1, RowCount = 7 };
            side.RowStyles.Add(new RowStyle(SizeType.Absolute, 58));
            side.RowStyles.Add(new RowStyle(SizeType.Absolute, 30));
            side.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            side.RowStyles.Add(new RowStyle(SizeType.Absolute, 56));
            side.RowStyles.Add(new RowStyle(SizeType.Absolute, 48));
            side.RowStyles.Add(new RowStyle(SizeType.Absolute, 46));
            side.RowStyles.Add(new RowStyle(SizeType.Absolute, 25));

            side.Controls.Add(new Label { Text = "WoW Launcher", Font = new Font("Georgia", 24),
                                Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft }, 0, 0);
            side.Controls.Add(new Label { Text = "Saved clients", ForeColor = Muted, Dock = DockStyle.Fill }, 0, 1);
            list.Dock = DockStyle.Fill;
            list.BorderStyle = BorderStyle.None;
            list.BackColor = Field;
            list.ForeColor = Ink;
            list.IntegralHeight = false;
            list.DrawMode = DrawMode.OwnerDrawFixed;
            list.ItemHeight = 34;
            list.DrawItem += DrawClient;
            list.SelectedIndexChanged += delegate { UpdateSelection(); };
            list.MouseClick += delegate(object sender, MouseEventArgs e)
            {
                int index = list.IndexFromPoint(e.Location);
                if (e.Button == MouseButtons.Left && index >= 0 &&
                    AddOnsButtonBounds(list.GetItemRectangle(index)).Contains(e.Location))
                    OpenAddOns((Client)list.Items[index]);
            };
            list.MouseDoubleClick += delegate(object sender, MouseEventArgs e)
            {
                int index = list.IndexFromPoint(e.Location);
                if (e.Button == MouseButtons.Left && index >= 0 &&
                    !AddOnsButtonBounds(list.GetItemRectangle(index)).Contains(e.Location))
                    LaunchSelected();
            };
            list.KeyDown += delegate(object sender, KeyEventArgs e)
            {
                if (!e.Control || e.KeyCode != Keys.O || list.SelectedItem == null) return;
                e.SuppressKeyPress = true;
                OpenAddOns((Client)list.SelectedItem);
            };
            side.Controls.Add(list, 0, 2);

            details.Dock = DockStyle.Fill;
            details.ForeColor = Muted;
            details.TextAlign = ContentAlignment.MiddleLeft;
            details.AutoEllipsis = true;
            side.Controls.Add(details, 0, 3);

            launch = Action("Launch", delegate { LaunchSelected(); });
            launch.BackColor = Gold;
            launch.ForeColor = Background;
            launch.Dock = DockStyle.Fill;
            side.Controls.Add(launch, 0, 4);
            AcceptButton = launch;

            var controls = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false, Padding = new Padding(0, 4, 0, 0) };
            controls.Controls.Add(Action("Add client", delegate { ChangeClient(-1); }));
            edit = Action("Edit", delegate { ChangeClient(list.SelectedIndex); });
            remove = Action("Remove", delegate { RemoveClient(); });
            controls.Controls.Add(edit);
            controls.Controls.Add(remove);
            side.Controls.Add(controls, 0, 5);

            status.ForeColor = Muted;
            status.Dock = DockStyle.Fill;
            status.AutoEllipsis = true;
            side.Controls.Add(status, 0, 6);

            layout.Controls.Add(side, 0, 0);
            layout.Controls.Add(new Artwork { Dock = DockStyle.Fill, Margin = Padding.Empty }, 1, 0);
            Controls.Add(layout);
            RefreshClients(0);
            Shown += delegate { realmTimer.Start(); RefreshRealms(); };
            realmTimer.Tick += delegate { RefreshRealms(); };
            FormClosed += delegate { realmTimer.Dispose(); };
        }

        private static Button Action(string caption, EventHandler click)
        {
            var button = new Button { Text = caption, Width = 98, Height = 34, BackColor = Field,
                                      ForeColor = Ink, FlatStyle = FlatStyle.Flat, UseVisualStyleBackColor = false };
            button.FlatAppearance.BorderColor = Color.FromArgb(64, 82, 105);
            button.Click += click;
            return button;
        }

        private void DrawClient(object sender, DrawItemEventArgs e)
        {
            if (e.Index < 0) return;
            bool selected = (e.State & DrawItemState.Selected) != 0;
            using (var background = new SolidBrush(selected ? Color.FromArgb(57, 75, 100) : Field))
                e.Graphics.FillRectangle(background, e.Bounds);
            Rectangle button = AddOnsButtonBounds(e.Bounds);
            var client = (Client)list.Items[e.Index];
            RealmStatus realm;
            string label = realms.TryGetValue(client, out realm) ? realm.Text : "Checking...";
            int statusWidth = TextRenderer.MeasureText(label, Font).Width + 4;
            var statusBounds = Rectangle.FromLTRB(button.Left - 8 - statusWidth, e.Bounds.Top, button.Left - 8, e.Bounds.Bottom);
            var text = Rectangle.FromLTRB(e.Bounds.Left + 12, e.Bounds.Top, statusBounds.Left - 6, e.Bounds.Bottom);
            Color color = label == "Online" ? Color.PaleGreen : label == "Offline" ? Color.LightSalmon : Muted;
            TextRenderer.DrawText(e.Graphics, label, Font, statusBounds, color,
                TextFormatFlags.VerticalCenter | TextFormatFlags.Right);
            using (var fill = new SolidBrush(Field))
            using (var border = new Pen(Color.FromArgb(89, 110, 136)))
            {
                e.Graphics.FillRectangle(fill, button);
                e.Graphics.DrawRectangle(border, button.X, button.Y, button.Width - 1, button.Height - 1);
            }
            TextRenderer.DrawText(e.Graphics, "AddOns", Font, button, Ink,
                                  TextFormatFlags.VerticalCenter | TextFormatFlags.HorizontalCenter);
            TextRenderer.DrawText(e.Graphics, list.Items[e.Index].ToString(), Font, text,
                                  selected ? Gold : Ink, TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
            if ((e.State & DrawItemState.Focus) != 0) e.DrawFocusRectangle();
        }

        private Rectangle AddOnsButtonBounds(Rectangle row)
        {
            int padding = Math.Max(5, row.Height / 6);
            int width = TextRenderer.MeasureText("AddOns", Font).Width + 2 * padding;
            int right = Math.Min(row.Right, list.ClientSize.Width);
            return new Rectangle(right - width - padding, row.Top + padding, width, row.Height - 2 * padding);
        }

        private void OpenAddOns(Client client)
        {
            try
            {
                string folder = store.AddOnsFolder(client);
                using (Process explorer = Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true, Verb = "open" })) { }
            }
            catch (Exception e) { ShowError(e); }
        }

        private void RefreshClients(int index)
        {
            list.BeginUpdate();
            try
            {
                list.Items.Clear();
                foreach (var client in clients) list.Items.Add(client);
                if (clients.Count > 0) list.SelectedIndex = Math.Min(Math.Max(index, 0), clients.Count - 1);
            }
            finally { list.EndUpdate(); }
            UpdateSelection();
        }

        private void UpdateSelection()
        {
            var client = list.SelectedItem as Client;
            launch.Enabled = edit.Enabled = remove.Enabled = client != null;
            RealmStatus realm;
            details.Text = client == null ? "Add a client to get started." : store.Resolve(client.Path) +
                Environment.NewLine + (realms.TryGetValue(client, out realm) ? realm.Detail : "Checking realm...");
        }

        private async void RefreshRealms()
        {
            if (checkingRealms || IsDisposed) return;
            checkingRealms = true;
            Client[] snapshot = clients.ToArray();
            try
            {
                var results = await Task.Run(async delegate
                {
                    var resultsByClient = new Dictionary<Client, RealmStatus>();
                    var checks = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
                    foreach (Client client in snapshot)
                    {
                        try
                        {
                            var endpoint = RealmEndpoint.Read(Path.GetDirectoryName(store.Resolve(client.Path)));
                            if (endpoint == null)
                            {
                                resultsByClient[client] = new RealmStatus { Text = "Unknown", Detail = "No server found in realmlist.wtf." };
                                continue;
                            }
                            bool reachable;
                            if (!checks.TryGetValue(endpoint.Address, out reachable))
                            {
                                reachable = await endpoint.IsReachable().ConfigureAwait(false);
                                checks[endpoint.Address] = reachable;
                            }
                            var text = reachable ? "Online" : "Offline";
                            resultsByClient[client] = new RealmStatus { Text = text, Detail = endpoint.Address + " - " + text };
                        }
                        catch (Exception error)
                        {
                            resultsByClient[client] = new RealmStatus { Text = "Unknown", Detail = error.Message };
                        }
                    }
                    return resultsByClient;
                });
                if (IsDisposed) return;
                realms = results;
                list.Invalidate();
                UpdateSelection();
            }
            finally { checkingRealms = false; }
            if (!IsDisposed && !clients.SequenceEqual(snapshot)) RefreshRealms();
        }

        private void ChangeClient(int index)
        {
            var current = index < 0 ? null : clients[index];
            using (var dialog = new ClientDialog(store, current, name => clients.Where((item, i) => i != index)
                .Any(item => String.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase))))
            {
                if (dialog.ShowDialog(this) != DialogResult.OK) return;
                var updated = new List<Client>(clients);
                if (index < 0) { index = updated.Count; updated.Add(dialog.Result); }
                else updated[index] = dialog.Result;
                Save(updated, index);
            }
        }

        private void RemoveClient()
        {
            int index = list.SelectedIndex;
            if (index < 0) return;
            if (MessageBox.Show(this, "Remove " + clients[index].Name + " from this list?", Text,
                MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            var updated = new List<Client>(clients);
            updated.RemoveAt(index);
            Save(updated, index);
        }

        private void Save(List<Client> updated, int index)
        {
            try { store.Write(updated); clients = updated; RefreshClients(index); RefreshRealms(); status.Text = "Client list saved."; }
            catch (Exception e) { ShowError(e); }
        }

        private void LaunchSelected()
        {
            var client = list.SelectedItem as Client;
            if (client == null) return;
            try
            {
                using (Process game = store.Launch(client)) { }
                status.Text = "Launched " + client.Name + ".";
            }
            catch (Exception e) { ShowError(e); }
        }

        private void ShowError(Exception e)
        {
            MessageBox.Show(this, e.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    internal sealed class ClientDialog : Form
    {
        private readonly TextBox name = new TextBox();
        private readonly TextBox path = new TextBox();
        internal Client Result { get; private set; }

        internal ClientDialog(ClientStore store, Client original, Func<string, bool> duplicate)
        {
            Text = original == null ? "Add WoW client" : "Edit WoW client";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            StartPosition = FormStartPosition.CenterParent;
            MaximizeBox = MinimizeBox = ShowInTaskbar = false;
            ClientSize = new Size(535, 190);
            Font = new Font("Segoe UI", 10);
            AutoScaleMode = AutoScaleMode.Dpi;
            name.SetBounds(20, 42, 495, 27);
            path.SetBounds(20, 105, 403, 27);
            name.Text = original == null ? "" : original.Name;
            path.Text = original == null ? "" : store.Resolve(original.Path);
            var browse = new Button { Text = "Browse..." };
            browse.SetBounds(433, 103, 82, 30);
            browse.Click += delegate
            {
                using (var files = new OpenFileDialog { Filter = "WoW.exe (Wow.exe)|Wow.exe|Executables (*.exe)|*.exe",
                    CheckFileExists = true, RestoreDirectory = true })
                {
                    if (files.ShowDialog(this) != DialogResult.OK) return;
                    path.Text = files.FileName;
                    if (String.IsNullOrWhiteSpace(name.Text))
                        name.Text = new DirectoryInfo(System.IO.Path.GetDirectoryName(files.FileName)).Name;
                }
            };
            var save = new Button { Text = "Save" };
            var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel };
            save.SetBounds(345, 145, 80, 30);
            cancel.SetBounds(435, 145, 80, 30);
            save.Click += delegate
            {
                try
                {
                    string label = name.Text.Trim(), executable = path.Text.Trim().Trim('"');
                    if (label.Length == 0) throw new InvalidDataException("Enter a name for this client.");
                    if (duplicate(label)) throw new InvalidDataException("That client name is already in use.");
                    if (executable.Length == 0 || !String.Equals(System.IO.Path.GetFileName(executable), "Wow.exe", StringComparison.OrdinalIgnoreCase)
                        || !File.Exists(store.Resolve(executable)))
                        throw new InvalidDataException("Select an existing Wow.exe.");
                    Result = new Client { Name = label, Path = store.MakePortable(executable) };
                    DialogResult = DialogResult.OK;
                }
                catch (Exception e) { MessageBox.Show(this, e.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning); }
            };
            var nameLabel = new Label { Text = "Client name", AutoSize = true, Location = new Point(20, 17) };
            var pathLabel = new Label { Text = "Path to Wow.exe", AutoSize = true, Location = new Point(20, 79) };
            Controls.AddRange(new Control[] {nameLabel, name, pathLabel, path, browse, save, cancel});
            AcceptButton = save;
            CancelButton = cancel;
        }
    }

    internal static class Program
    {
        [STAThread]
        private static void Main()
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            try { Application.Run(new LauncherForm(new ClientStore(AppDomain.CurrentDomain.BaseDirectory))); }
            catch (Exception e) { MessageBox.Show(e.Message, "WoW Launcher", MessageBoxButtons.OK, MessageBoxIcon.Error); }
        }
    }
}
