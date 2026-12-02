using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

internal static class EntryPoint
{
    private const int ErrorCancelled = 1223;

    [STAThread]
    private static void Main(string[] args)
    {
        string root = Path.GetFullPath(AppDomain.CurrentDomain.BaseDirectory).TrimEnd(Path.DirectorySeparatorChar);
        if (args.Length == 2 && args[0] == "--game-overlay")
        {
            long target;
            if (!Int64.TryParse(args[1], out target) || target == 0) { Environment.ExitCode = 2; return; }
            GameOverlayWindow.Run(root, new IntPtr(target));
            return;
        }
        string verification = args.Length == 2 && args[0] == "--verify-ui" ? args[1] : null;
        // The unattended UI check does not run the game client.
        if (verification == null && !EnsureAdministrator(root)) return;

        string key;
        using (var sha = SHA256.Create())
            key = BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(root.ToUpperInvariant())));
        bool acquired;
        string installer = null;
        using (var single = new Mutex(true, @"Local\Lumine2-" + key, out acquired))
        {
            if (!acquired)
            {
                MessageBox.Show("桌面窗口已经打开。", LauncherBrand.Name);
                return;
            }
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            try
            {
                using (var window = new LumineWindow(root, verification))
                {
                    Application.Run(window);
                    installer = window.UpdateInstaller;
                }
            }
            finally { single.ReleaseMutex(); }
        }
        if (installer != null)
        {
            try
            {
                using (var update = Process.Start(new ProcessStartInfo(installer) {
                    WorkingDirectory = root, UseShellExecute = true,
                }))
                    if (update == null) throw new IOException("无法启动更新安装程序。");
            }
            catch (Exception error)
            {
                MessageBox.Show("无法启动更新安装程序。\n" + error.Message, LauncherBrand.Name,
                                MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }
    }

    private static bool EnsureAdministrator(string root)
    {
        using (var identity = WindowsIdentity.GetCurrent())
        {
            if (new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
                return true;
        }

        try
        {
            var start = new ProcessStartInfo(Application.ExecutablePath)
            {
                Verb = "runas",
                UseShellExecute = true,
                WorkingDirectory = root,
            };
            using (var elevated = Process.Start(start))
            {
                if (elevated == null)
                    MessageBox.Show("未能以管理员身份启动 Lumine2。", LauncherBrand.Name,
                                    MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }
        catch (Win32Exception error)
        {
            if (error.NativeErrorCode != ErrorCancelled)
                MessageBox.Show("无法以管理员身份启动 Lumine2。\n" + error.Message, LauncherBrand.Name,
                                MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        return false;
    }
}

internal sealed class LumineWindow : Form
{
    private const int DefaultPanelPort = 8765;
    private const string Protocol = "lumine2-windows-panel/1";
    private const string WebViewInstallerName = "MicrosoftEdgeWebView2RuntimeInstallerX64.exe";
    // Keep the URL, byte count and digest in sync with tools/build_package.py.
    private const string WebViewInstallerUrl = "https://msedge.sf.dl.delivery.mp.microsoft.com/filestreamingservice/files/58f85fae-b5f5-4443-9b8d-6d4cf627d6f6/" + WebViewInstallerName;
    private const string WebViewInstallerSha256 = "45769d66809a9652050f8a91ab5329881b65cc4123fe7c733841deefbef91bf6";
    private const long WebViewInstallerSize = 294302984;
    private const int DownloadBlockSize = 4 * 1024 * 1024;
    private readonly string root, data, scratch, verification, origin;
    private readonly int panelPort;
    private readonly HttpClient http = new HttpClient(new HttpClientHandler { UseProxy = false });
    private readonly WebView2 view = new WebView2 { Dock = DockStyle.Fill };
    private readonly Label status = new Label { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter,
                                                Text = "正在启动" + LauncherBrand.Name + "…", Font = new Font("Microsoft YaHei UI", 13) };
    private Process panelProcess;
    private CancellationTokenSource installerDownload;
    private CancellationTokenSource releaseCheck;
    private ReleaseUpdate releaseUpdater;
    private ReleaseUpdate.Available downloadedUpdate;
    internal string UpdateInstaller { get; private set; }
    private bool cancelStartup;
    private bool identified, starting = true, closing, complete;

    public LumineWindow(string root, string verification)
    {
        this.root = root;
        this.verification = verification;
        int requestedPort;
        panelPort = verification != null
            && Int32.TryParse(Environment.GetEnvironmentVariable("LUMINE_PANEL_PORT"), out requestedPort)
            && requestedPort >= 1024 && requestedPort <= 65535
            ? requestedPort : DefaultPanelPort;
        origin = "http://127.0.0.1:" + panelPort.ToString(CultureInfo.InvariantCulture);
        data = Environment.GetEnvironmentVariable("LUMINE_DATA") ?? Path.Combine(root, "data");
        scratch = Path.Combine(data, "tmp");
        http.Timeout = TimeSpan.FromSeconds(20);
        Text = LauncherBrand.Name;
        Icon = System.Drawing.Icon.ExtractAssociatedIcon(Application.ExecutablePath);
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(1120, 770);
        MinimumSize = new Size(660, 590);
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Color.White;
        view.DefaultBackgroundColor = Color.White;
        view.Visible = false;
        Controls.Add(view);
        Controls.Add(status);
        if (verification != null)
        {
            StartPosition = FormStartPosition.Manual;
            Location = new Point(-2400, -1200);
            ShowInTaskbar = false;
        }
    }

    protected override bool ShowWithoutActivation { get { return verification != null; } }

    protected override void OnHandleCreated(EventArgs args)
    {
        base.OnHandleCreated(args);
        const int immersiveDarkMode = 20;
        int disabled = 0;
        DwmSetWindowAttribute(Handle, immersiveDarkMode, ref disabled, sizeof(int));
    }

    protected override async void OnShown(EventArgs args)
    {
        base.OnShown(args);
        try
        {
            Directory.CreateDirectory(scratch);
            Environment.SetEnvironmentVariable("TEMP", scratch);
            Environment.SetEnvironmentVariable("TMP", scratch);
            var environment = await OpenRuntime();
            await StartPanel();
            await view.EnsureCoreWebView2Async(environment);
            var core = view.CoreWebView2;
            core.Profile.PreferredColorScheme = CoreWebView2PreferredColorScheme.Light;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.AreDevToolsEnabled = false;
            core.NavigationStarting += (_, navigation) => {
                if (!IsLocal(navigation.Uri)) navigation.Cancel = true;
            };
            core.NewWindowRequested += (_, request) => {
                request.Handled = true;
                Uri link;
                if (request.IsUserInitiated && Uri.TryCreate(request.Uri, UriKind.Absolute, out link) && link.Scheme == "https")
                    Process.Start(new ProcessStartInfo(link.AbsoluteUri) { UseShellExecute = true });
            };
            core.WebMessageReceived += Receive;
            if (verification != null) core.NavigationCompleted += Verify;
            view.Visible = true;
            status.Visible = false;
            core.Navigate(origin + "/");
        }
        catch (Exception error)
        {
            if (!cancelStartup)
            {
                Report(error);
                if (verification != null) Environment.ExitCode = 1;
                if (verification == null)
                    MessageBox.Show(this, error.Message + "\n\n详细信息位于 data\\logs。", LauncherBrand.Name, MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }
        finally
        {
            starting = false;
            if (!view.Visible) Close();
        }
    }

    private async Task<CoreWebView2Environment> OpenRuntime()
    {
        string profile = Path.Combine(data, "webview2-profile");
        try { return await CoreWebView2Environment.CreateAsync(null, profile); }
        catch (WebView2RuntimeNotFoundException) { }

        string installer = Path.Combine(root, "runtime", "webview2", WebViewInstallerName);
        bool bundled = File.Exists(installer);
        bool online = File.Exists(Path.Combine(root, "launcher", "runtime_manifest.json"));
        if ((!bundled && !online) || verification != null)
            throw new FileNotFoundException("找不到 Microsoft WebView2 运行时。请使用完整一键包内的离线安装程序。", installer);

        string message = bundled
            ? "此电脑需要 Microsoft WebView2 才能显示桌面界面。现在用包内的微软离线安装程序安装吗？"
            : "此电脑需要 Microsoft WebView2 才能显示桌面界面。现在从微软下载约 294 MB 的安装程序并安装吗？";
        if (MessageBox.Show(this, message, "安装 WebView2", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
        {
            cancelStartup = true;
            throw new OperationCanceledException();
        }

        if (!bundled)
        {
            using (var download = new CancellationTokenSource())
            {
                installerDownload = download;
                try { installer = await DownloadWebViewInstaller(download.Token); }
                finally { installerDownload = null; }
                download.Token.ThrowIfCancellationRequested();
            }
        }

        status.Text = "正在安装 Microsoft WebView2…";
        using (var process = Process.Start(new ProcessStartInfo(installer, "/silent /install") { UseShellExecute = false, CreateNoWindow = true }))
        {
            await Task.Run(() => process.WaitForExit());
            if (process.ExitCode != 0)
                throw new InvalidOperationException("WebView2 安装失败，退出代码 " + process.ExitCode + "。可以重新打开 Lumine2 重试，或手动运行安装程序。\n" + installer);
        }
        return await CoreWebView2Environment.CreateAsync(null, profile);
    }

    private async Task<string> DownloadWebViewInstaller(CancellationToken token)
    {
        string folder = Path.Combine(data, "webview2");
        string installer = Path.Combine(folder, WebViewInstallerName);
        string partial = Path.Combine(scratch, WebViewInstallerName + ".part");
        Directory.CreateDirectory(folder);
        status.Text = "正在检查 Microsoft WebView2 安装程序…";
        if (await Task.Run(() => InstallerMatches(installer), token)) return installer;

        // The host can be running on a .NET Framework version that defaults to legacy TLS.
        ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
        try
        {
            using (var client = new HttpClient { Timeout = TimeSpan.FromSeconds(45), MaxResponseContentBufferSize = DownloadBlockSize })
            using (var output = new FileStream(partial, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None, 65536, true))
            {
                long offset = output.Length;
                if (offset != WebViewInstallerSize)
                {
                    // The last write might have been interrupted. Resume at the last complete block.
                    offset = offset > WebViewInstallerSize ? 0 : offset - offset % DownloadBlockSize;
                    output.SetLength(offset);
                }
                output.Position = offset;
                while (offset < WebViewInstallerSize)
                {
                    status.Text = "正在从微软下载 WebView2… " + (offset * 100 / WebViewInstallerSize)
                        + "%\n关闭窗口后可以从进度断点继续";
                    byte[] chunk = await DownloadWebViewBlock(client, offset, token);
                    await output.WriteAsync(chunk, 0, chunk.Length, token);
                    offset += chunk.Length;
                }
            }
        }
        catch (Exception error)
        {
            token.ThrowIfCancellationRequested();
            if (error is HttpRequestException || error is OperationCanceledException || error is IOException || error is InvalidDataException)
                throw new IOException("WebView2 下载未完成。请确认网络和磁盘空间，再打开 Lumine2 继续下载。", error);
            throw;
        }

        status.Text = "正在校验 Microsoft WebView2 安装程序…";
        if (!await Task.Run(() => InstallerMatches(partial), token))
        {
            using (var invalid = new FileStream(partial, FileMode.Truncate, FileAccess.Write)) { }
            throw new InvalidDataException("WebView2 安装程序校验失败。请重新打开 Lumine2 下载。");
        }
        token.ThrowIfCancellationRequested();
        if (File.Exists(installer)) File.Replace(partial, installer, null);
        else File.Move(partial, installer);
        return installer;
    }

    private static async Task<byte[]> DownloadWebViewBlock(HttpClient client, long offset, CancellationToken token)
    {
        long end = Math.Min(offset + DownloadBlockSize, WebViewInstallerSize) - 1;
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                using (var request = new HttpRequestMessage(HttpMethod.Get, WebViewInstallerUrl))
                {
                    request.Headers.Range = new RangeHeaderValue(offset, end);
                    using (var response = await client.SendAsync(request, token))
                    {
                        response.EnsureSuccessStatusCode();
                        var range = response.Content.Headers.ContentRange;
                        if (response.StatusCode != HttpStatusCode.PartialContent || range == null || range.From != offset
                            || range.To != end || range.Length != WebViewInstallerSize)
                            throw new InvalidDataException("微软下载服务返回了不匹配的文件范围。");
                        byte[] bytes = await response.Content.ReadAsByteArrayAsync();
                        if (bytes.LongLength != end - offset + 1) throw new IOException("WebView2 文件分块传输不完整。");
                        return bytes;
                    }
                }
            }
            catch (Exception error)
            {
                token.ThrowIfCancellationRequested();
                if (attempt >= 2 || !(error is HttpRequestException || error is OperationCanceledException || error is IOException)) throw;
            }
            await Task.Delay(1000 << attempt, token);
        }
    }

    private static bool InstallerMatches(string installer)
    {
        var file = new FileInfo(installer);
        if (!file.Exists || file.Length != WebViewInstallerSize) return false;
        using (var input = file.OpenRead())
        using (var sha = SHA256.Create())
        {
            string digest = BitConverter.ToString(sha.ComputeHash(input)).Replace("-", "");
            return String.Equals(digest, WebViewInstallerSha256, StringComparison.OrdinalIgnoreCase);
        }
    }

    private async Task StartPanel()
    {
        string python = Path.Combine(root, @"runtime\python\pythonw.exe");
        string panel = Path.Combine(root, @"panel\app.py");
        if (!File.Exists(python) || !File.Exists(panel) || !File.Exists(Path.Combine(root, @"panel\web\assets\app.js")))
            throw new FileNotFoundException("应用文件缺失，请重新运行「" + LauncherBrand.Name + ".exe」。");
        if (await Identify())
        {
            if (verification != null)
                throw new InvalidOperationException("验收需要独立的控制服务，当前端口已在使用。");
            identified = true;
            return;
        }

        var start = new ProcessStartInfo(python, "-B \"" + panel + "\" --manual-start") {
            WorkingDirectory = root, UseShellExecute = false, CreateNoWindow = true,
        };
        start.EnvironmentVariables["LUMINE_DATA"] = data;
        start.EnvironmentVariables["LUMINE_PANEL_PORT"] = panelPort.ToString(CultureInfo.InvariantCulture);
        start.EnvironmentVariables["PYTHONUTF8"] = "1";
        panelProcess = Process.Start(start);
        for (int i = 0; i < 100; i++)
        {
            if (await Identify()) { identified = true; return; }
            if (panelProcess.HasExited) break;
            await Task.Delay(180);
        }
        throw new InvalidOperationException("本机控制服务无法启动。请检查端口 " + panelPort + " 和 data\\logs\\panel.log。");
    }

    private async Task<bool> Identify()
    {
        string json;
        try { json = await http.GetStringAsync(origin + "/api/identity"); }
        catch (Exception ex)
        {
            if (ex is HttpRequestException || ex is TaskCanceledException) return false;
            throw;
        }
        var payload = new JavaScriptSerializer().Deserialize<PanelIdentity>(json);
        if (payload == null || payload.protocol != Protocol || !String.Equals(payload.package, root, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("本机端口 " + panelPort + " 已被另一份控制面板或其他程序占用。");
        return true;
    }

    private sealed class PanelIdentity
    {
        public string protocol { get; set; }
        public string package { get; set; }
    }

    private bool IsLocal(string source)
    {
        Uri uri;
        return Uri.TryCreate(source, UriKind.Absolute, out uri) && uri.GetLeftPart(UriPartial.Authority) == origin;
    }

    private async void Receive(object sender, CoreWebView2WebMessageReceivedEventArgs args)
    {
        if (!IsLocal(args.Source)) return;
        string message = args.TryGetWebMessageAsString();
        if (message == "browse")
        {
            using (var picker = new FolderBrowserDialog { Description = "选择已下载的 Lumine2 模型目录", ShowNewFolderButton = false })
                if (picker.ShowDialog(this) == DialogResult.OK) view.CoreWebView2.PostWebMessageAsString(picker.SelectedPath);
        }
        else if (message == "update:check") await CheckReleaseUpdate();
        else if (message == "update:install") InstallReleaseUpdate();
    }

    private async Task CheckReleaseUpdate()
    {
        if (releaseCheck != null || closing) return;
        using (var cancellation = new CancellationTokenSource(TimeSpan.FromMinutes(5)))
        {
            releaseCheck = cancellation;
            downloadedUpdate = null;
            PublishUpdate("checking", "正在检查 GitHub Release…");
            try
            {
                if (releaseUpdater == null) releaseUpdater = new ReleaseUpdate(root);
                var candidate = await releaseUpdater.FindAsync(LauncherBrand.Version, cancellation.Token);
                if (candidate == null)
                {
                    PublishUpdate("current", "当前已是最新可用版本。");
                    return;
                }
                PublishUpdate("downloading", "正在下载更新…", candidate);
                await releaseUpdater.DownloadAsync(candidate, done =>
                    PublishUpdate("downloading", "正在下载更新…", candidate, done), cancellation.Token);
                downloadedUpdate = candidate;
                PublishUpdate("ready", "已下载并校验。安装后会重启程序。", candidate, candidate.Size);
            }
            catch (OperationCanceledException)
            {
                if (!closing) PublishUpdate("error", "检查或下载超时，请重试。");
            }
            catch (Exception error)
            {
                Report(error);
                PublishUpdate("error", "更新失败。 " + error.Message);
            }
            finally { releaseCheck = null; }
        }
    }

    private void InstallReleaseUpdate()
    {
        if (downloadedUpdate == null || releaseCheck != null || closing || UpdateInstaller != null) return;
        try
        {
            UpdateInstaller = releaseUpdater.GetInstaller(downloadedUpdate);
            PublishUpdate("installing", "正在关闭程序并安装更新…", downloadedUpdate);
            Close();
        }
        catch (Exception error)
        {
            UpdateInstaller = null;
            Report(error);
            PublishUpdate("error", error.Message);
        }
    }

    private void PublishUpdate(string phase, string detail, ReleaseUpdate.Available update = null, long done = 0)
    {
        if (IsDisposed || view.IsDisposed || view.CoreWebView2 == null) return;
        view.CoreWebView2.PostWebMessageAsJson(new JavaScriptSerializer().Serialize(new {
            channel = "release-update", phase, detail,
            version = update == null ? null : update.Version.ToString(),
            total = update == null ? 0 : update.Size,
            done,
        }));
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    private async void Verify(object sender, CoreWebView2NavigationCompletedEventArgs args)
    {
        if (!args.IsSuccess)
        {
            FailVerification(new InvalidOperationException(args.WebErrorStatus.ToString()));
            return;
        }
        try
        {
            const string primaryFillReady = @"(() => {
                const buttons = Array.from(document.querySelectorAll('button.primary-action'))
                    .filter(button => button.offsetWidth > 0);
                return buttons.length > 0 && buttons.every(button => {
                    const layer = button.querySelector(':scope > .liquid-fill');
                    const svg = layer?.querySelector('svg');
                    if (!svg) return false;
                    const bounds = layer.getBoundingClientRect();
                    const pigment = svg.getBoundingClientRect();
                    return pigment.width >= bounds.width - 0.5 && pigment.height >= bounds.height - 0.5;
                });
            })()";
            const string creditReady = @"(() => {
                const credit = document.querySelector('.workspace-credit');
                const link = credit?.querySelector('a');
                const page = document.querySelector('.workspace-page');
                if (!credit || !link || !page) return false;
                const bounds = credit.getBoundingClientRect();
                return credit.textContent.trim() === 'made by 躁动的氨气'
                    && link.textContent.trim() === '躁动的氨气'
                    && link.href === 'https://github.com/zaodonganqi'
                    && link.target === '_blank'
                    && getComputedStyle(link).textDecorationLine.includes('underline')
                    && link.getBoundingClientRect().left < 120
                    && Math.abs(bounds.bottom - window.innerHeight) < 2
                    && page.getBoundingClientRect().bottom <= bounds.top + 1;
            })()";
            for (int i = 0; i < 120; i++)
            {
                string json = await view.CoreWebView2.ExecuteScriptAsync("document.body.textContent");
                string text = new JavaScriptSerializer().Deserialize<string>(json);
                bool onlineFirstRun = text != null && (text.Contains("首次使用需下载推理环境") || text.Contains("推理环境待下载"));
                if (text != null && text.Contains("一键启动") && (text.Contains("内置运行环境正常") || onlineFirstRun))
                {
                    if (onlineFirstRun && await view.CoreWebView2.ExecuteScriptAsync(
                        "Array.from(document.querySelectorAll('button')).some(x => x.textContent.trim() === '一键启动' && !x.disabled)") != "true")
                    {
                        await Task.Delay(350);
                        continue;
                    }
                    await WaitForWebCondition(
                        "!document.querySelector('.app-theme-switch') && " +
                        "!document.documentElement.hasAttribute('data-theme') && " +
                        "getComputedStyle(document.documentElement).colorScheme.includes('light')");
                    await WaitForWebCondition(
                        "document.title === " + new JavaScriptSerializer().Serialize(LauncherBrand.Name) +
                        " && document.querySelector('.brand img')?.naturalWidth > 0" +
                        " && document.querySelector('.brand-version')?.textContent === " +
                        new JavaScriptSerializer().Serialize("v" + LauncherBrand.Version));
                    await WaitForWebCondition(creditReady);
                    await WaitForWebCondition("document.activeElement === document.querySelector('.workspace')");
                    string chrome = await view.CoreWebView2.ExecuteScriptAsync(@"(() => {
                        const workspace = document.querySelector('.workspace');
                        const tab = workspace.querySelector('.workspace-header [data-tab-id=setup]');
                        tab.focus({ preventScroll: true });
                        const tabFocused = document.activeElement === tab;
                        const tabOutline = getComputedStyle(tab).outlineStyle;
                        workspace.focus({ preventScroll: true });
                        const badge = workspace.querySelector('.badge');
                        return {
                            tabFocused, tabOutline,
                            badgeRadius: badge && getComputedStyle(badge).borderRadius,
                            badgeDot: badge && getComputedStyle(badge, '::before').content,
                        };
                    })()");
                    var appearance = new JavaScriptSerializer().Deserialize<System.Collections.Generic.Dictionary<string, object>>(chrome);
                    if (!Object.Equals(appearance["tabFocused"], true) || !Object.Equals(appearance["tabOutline"], "none") ||
                        !Object.Equals(appearance["badgeRadius"], "99px") || !Object.Equals(appearance["badgeDot"], "\"\""))
                        throw new InvalidOperationException("顶部焦点或状态徽标样式异常：" + chrome);
                    await WaitForWebCondition(primaryFillReady);
                    await CaptureView("");
                    const string cta = "document.querySelector('main .primary-action:not(:disabled)')";
                    await view.CoreWebView2.ExecuteScriptAsync(
                        cta + ".dispatchEvent(new PointerEvent('pointerenter', { pointerType: 'mouse' }))");
                    await WaitForWebCondition(cta + ".querySelector('feGaussianBlur').getAttribute('stdDeviation') === '3'");
                    await CaptureView("-primary-hover");
                    await view.CoreWebView2.ExecuteScriptAsync(
                        cta + ".dispatchEvent(new PointerEvent('pointerleave', { pointerType: 'mouse' }))");
                    await WaitForWebCondition(cta + ".querySelector('feGaussianBlur').getAttribute('stdDeviation') === '12'");
                    await ClickWebButton("设置");
                    await WaitForWebCondition(
                        "document.querySelector('.sd-dialog-layer[data-visible=true] [role=dialog]')?.innerText.includes('软件更新') === true && " +
                        "Array.from(document.querySelectorAll('.sd-dialog-layer[data-visible=true] button')).some(x => x.textContent.trim() === '检查更新' && !x.disabled)");
                    await WaitForWebCondition(primaryFillReady);
                    await Task.Delay(360);
                    await CaptureView("-settings");
                    await ClickWebButton("关闭", ".sd-dialog-layer[data-visible=true] button");
                    await WaitForWebCondition("!document.querySelector('.sd-dialog-layer[data-visible=true]')");
                    if (onlineFirstRun)
                    {
                        await ClickWebButton("一键启动");
                        await WaitForWebCondition("document.querySelector('.sd-dialog-layer[data-visible=true] [role=dialog]')?.innerText.includes('准备首次运行') === true");
                        await Task.Delay(360);
                        await CaptureView("-prepare");
                        await ClickWebButton("取消", ".sd-dialog-layer[data-visible=true] button");
                        await WaitForWebCondition("!document.querySelector('.sd-dialog-layer[data-visible=true]')");
                    }
                    await ClickWebButton("导入模型");
                    await WaitForWebCondition("document.querySelector('.sd-dialog-layer[data-visible=true] [role=dialog]') !== null");
                    await Task.Delay(360);
                    await CaptureView("-dialog");
                    await ClickWebButton("取消", ".sd-dialog-layer[data-visible=true] button");
                    await WaitForWebCondition("!document.querySelector('.sd-dialog-layer[data-visible=true]')");
                    ClientSize = new Size(690, 750);
                    await Task.Delay(420);
                    await CaptureView("-setup-narrow");
                    await VerifyRunModes();
                    await ClickWebButton("游戏控制");
                    await WaitForWebCondition("document.querySelector('[data-ui=select-trigger]') !== null");
                    await Task.Delay(420);
                    await WaitForWebCondition(creditReady);
                    await CaptureView("-play-narrow");
                    await view.CoreWebView2.ExecuteScriptAsync("document.querySelector('[data-ui=select-trigger]').click()");
                    await WaitForWebCondition("document.querySelector('[data-ui=select-trigger][aria-expanded=true]') !== null");
                    await Task.Delay(360);
                    await CaptureView("-select");
                    await view.CoreWebView2.ExecuteScriptAsync(
                        "document.querySelector('[data-ui=select-trigger]').click(); " +
                        "const page = document.querySelector('.workspace-page'); page.scrollTop = page.scrollHeight;");
                    await WaitForWebCondition("document.querySelector('.workspace-page').scrollTop > 0");
                    await WaitForWebCondition(creditReady);
                    await Task.Delay(360);
                    await CaptureView("-play-scroll");
                    await GameOverlayWindow.VerifyAsync(root, verification, Handle);
                    File.WriteAllText(verification, text, Encoding.UTF8);
                    Close();
                    return;
                }
                await Task.Delay(350);
            }
        }
        catch (Exception error) { FailVerification(error); return; }
        FailVerification(new TimeoutException("WebView2 did not reach the setup screen."));
    }

    private void FailVerification(Exception error)
    {
        Report(error);
        Environment.ExitCode = 1;
        Close();
    }

    private async Task VerifyRunModes()
    {
        const string modes = ".run-mode .sd-tabs button";
        const string tabs = ".workspace-header .sd-tabs button";
        await WaitForWebCondition(
            "document.querySelectorAll('.run-mode .sd-tabs button').length === 3 && " +
            "document.querySelector('.run-mode .sd-tabs-pill[data-ready=true]') !== null && " +
            "Number(getComputedStyle(document.querySelector('main > .motion-switch')).opacity) === 1");
        await view.CoreWebView2.ExecuteScriptAsync(@"(() => {
            const group = document.querySelector('.run-mode');
            const panel = document.querySelector('main > .motion-switch');
            const indicator = group.querySelector('.sd-tabs-pill');
            const start = indicator.style.left;
            let flashed = false;
            const observer = new MutationObserver(() => {
                if (group.disabled || Number(getComputedStyle(panel).opacity) < 0.95) flashed = true;
            });
            observer.observe(group, { attributes: true, attributeFilter: ['disabled'] });
            observer.observe(panel, { attributes: true, attributeFilter: ['style'] });
            window.modeSwitchStayedVisible = () => {
                observer.disconnect();
                return !flashed && indicator.style.left !== start;
            };
        })()");
        await ClickWebButton("仅服务端", modes);
        await WaitForWebCondition("document.querySelector('.run-mode [data-tab-id=server][data-tab-active=true]') !== null");
        await WaitForWebCondition("window.modeSwitchStayedVisible()");
        await ClickWebButton("模型服务", tabs);
        await WaitForWebCondition(
            "Array.from(document.querySelectorAll('.field')).some(x => x.innerText.includes('监听端口') && x.querySelector('.sd-field'))");
        await Task.Delay(360);
        await CaptureView("-server-mode");
        await ClickWebButton("仅客户端", modes);
        await WaitForWebCondition(
            "document.querySelector('.run-mode [data-tab-id=client][data-tab-active=true]') !== null && " +
            "document.querySelector('.sd-field[placeholder=\"192.168.1.20\"]') !== null && " +
            "document.querySelector('.overlay-option .app-checkbox input') !== null");
        await WaitForWebCondition(
            "(() => { const box = document.querySelector('.overlay-option .app-checkbox input'); " +
            "return box && !box.disabled && !box.checked; })()");
        await view.CoreWebView2.ExecuteScriptAsync("document.querySelector('.overlay-option .app-checkbox input').click()");
        await WaitForWebCondition("document.querySelector('.overlay-option .app-checkbox input')?.checked === true");
        await view.CoreWebView2.ExecuteScriptAsync("document.querySelector('.overlay-option .app-checkbox input').click()");
        await Task.Delay(360);
        await CaptureView("-client-mode");
        await ClickWebButton("环境与模型", tabs);
        await WaitForWebCondition("document.querySelector('main h1')?.textContent === '准备客户端'");
        await ClickWebButton("本机一体", modes);
        await WaitForWebCondition(
            "document.querySelector('.run-mode [data-tab-id=local][data-tab-active=true]') !== null && " +
            "document.querySelector('main h1')?.textContent === '环境与模型'");
    }

    private async Task WaitForWebCondition(string expression)
    {
        for (int attempt = 0; attempt < 25; attempt++)
        {
            if (await view.CoreWebView2.ExecuteScriptAsync(expression) == "true") return;
            await Task.Delay(120);
        }
        throw new TimeoutException("WebView2 验收未达到预期界面状态：" + expression);
    }

    private Task<string> ClickWebButton(string label, string selector = "button")
    {
        var json = new JavaScriptSerializer();
        return view.CoreWebView2.ExecuteScriptAsync("Array.from(document.querySelectorAll(" + json.Serialize(selector)
            + ")).find(x => x.textContent.trim() === " + json.Serialize(label) + ").click()");
    }

    private async Task CaptureView(string suffix)
    {
        string filename = Path.Combine(Path.GetDirectoryName(verification), Path.GetFileNameWithoutExtension(verification) + suffix + ".png");
        using (var image = File.Create(filename))
            await view.CoreWebView2.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, image);
    }

    protected override async void OnFormClosing(FormClosingEventArgs args)
    {
        if (complete) { base.OnFormClosing(args); return; }
        if (starting || closing)
        {
            if (installerDownload != null)
            {
                cancelStartup = true;
                installerDownload.Cancel();
            }
            args.Cancel = true;
            return;
        }
        if (releaseCheck != null) releaseCheck.Cancel();
        if (!identified)
        {
            if (panelProcess != null && !panelProcess.HasExited) panelProcess.Kill();
            base.OnFormClosing(args);
            return;
        }
        args.Cancel = closing = true;
        try
        {
            using (var request = new HttpRequestMessage(HttpMethod.Post, origin + "/api/panel/shutdown"))
            {
                request.Headers.Add("X-Lumine2-Panel", Protocol);
                request.Content = new StringContent("{}", Encoding.UTF8, "application/json");
                using (var response = await http.SendAsync(request)) response.EnsureSuccessStatusCode();
            }
            var process = panelProcess;
            if (process != null && !await Task.Run(() => process.WaitForExit(5000)))
                throw new TimeoutException("后台服务仍在退出，请稍后重试。");
            complete = true;
            BeginInvoke(new Action(Close));
        }
        catch (Exception error)
        {
            Report(error);
            if (panelProcess != null && panelProcess.HasExited) { complete = true; BeginInvoke(new Action(Close)); }
            else if (UpdateInstaller != null)
            {
                UpdateInstaller = null;
                PublishUpdate("ready", "后台服务仍在退出，请稍后再试。", downloadedUpdate, downloadedUpdate.Size);
            }
            else if (verification == null) MessageBox.Show("后台服务仍在退出，请稍后重试。", LauncherBrand.Name);
        }
        finally { closing = false; }
    }

    protected override void OnFormClosed(FormClosedEventArgs args)
    {
        view.Dispose();
        http.Dispose();
        if (releaseUpdater != null) releaseUpdater.Dispose();
        if (panelProcess != null) panelProcess.Dispose();
        base.OnFormClosed(args);
    }

    private void Report(Exception error)
    {
        try
        {
            string folder = Path.Combine(data, "logs");
            Directory.CreateDirectory(folder);
            File.AppendAllText(Path.Combine(folder, "desktop.log"), DateTime.Now + " " + error + Environment.NewLine);
        }
        catch (IOException) { }
    }
}
