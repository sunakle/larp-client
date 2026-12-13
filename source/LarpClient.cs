using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;

internal sealed class LaunchConfig
{
    public string title { get; set; }
    public string version { get; set; }
    public string java { get; set; }
    public string[] classpath { get; set; }
    public string[] jvmArgs { get; set; }
    public string mainClass { get; set; }
    public string[] gameArgs { get; set; }
}

internal sealed class ClientSettings
{
    public string username { get; set; }
    public int memoryMb { get; set; }
}

internal static class Client
{
    internal static readonly string Root = Path.GetFullPath(AppDomain.CurrentDomain.BaseDirectory).TrimEnd(Path.DirectorySeparatorChar);
    internal static readonly JavaScriptSerializer Json = new JavaScriptSerializer();
    internal static readonly UTF8Encoding Utf8 = new UTF8Encoding(false);

    [STAThread]
    private static int Main(string[] args)
    {
        bool check = args.Length > 0 && args[0] == "--check";
        bool autoLaunch = args.Length > 0 && args[0] == "--launch";
        try
        {
            if(args.Length == 2 && args[0] == "--export-assets") { Brand.ExportAssets(args[1]); return 0; }
            if(args.Length == 2 && (args[0] == "--preview" || args[0] == "--preview-disabled" || args[0] == "--preview-skin")) {
                Application.EnableVisualStyles(); Application.SetCompatibleTextRenderingDefault(false);
                using(Form preview=args[0]=="--preview-skin" ? (Form)new SkinDialog() : new LauncherForm(new LaunchConfig {title="LARP Client",version="1.21.11"},null,4096)) {
                    if(args[0]=="--preview-disabled")((LauncherForm)preview).PreviewPlaying();
                    preview.ShowInTaskbar=false; preview.StartPosition=FormStartPosition.Manual; preview.Location=new Point(-30000,-30000); preview.Show(); Application.DoEvents();
                    using(var image=new Bitmap(preview.Width,preview.Height)) {preview.DrawToBitmap(image,new Rectangle(Point.Empty,image.Size));using(var clientImage=image.Clone(new Rectangle(preview.PointToScreen(Point.Empty).X-preview.Left,preview.PointToScreen(Point.Empty).Y-preview.Top,preview.ClientSize.Width,preview.ClientSize.Height),System.Drawing.Imaging.PixelFormat.Format32bppArgb)) clientImage.Save(args[1],System.Drawing.Imaging.ImageFormat.Png);}
                } return 0;
            }
            LaunchConfig config = LoadConfig();
            if (check)
            {
                Validate(config);
                WriteJson("logs/check-result.json", new { ok = true, version = config.version, checkedAt = DateTime.UtcNow.ToString("o") });
                return 0;
            }
            string autoName = autoLaunch && args.Length > 1 ? args[1] : null;
            int memory = 4096;
            if (autoLaunch && args.Length > 2 && !int.TryParse(args[2], NumberStyles.None, CultureInfo.InvariantCulture, out memory))
                throw new InvalidDataException("Память указывается числом в МиБ.");
            if (autoLaunch && autoName == null)
                throw new InvalidDataException("Использование: --launch Player [4096]");
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            LauncherForm form = new LauncherForm(config, autoName, memory);
            Application.Run(form);
            return form.ResultCode;
        }
        catch (Exception error)
        {
            try { WriteJson(check ? "logs/check-result.json" : "logs/launcher-error.json", new { ok = false, error = error.Message }); }
            catch { }
            if (!check && !autoLaunch)
                MessageBox.Show(error.Message, "LARP Client", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }
    }

    internal static string LocalPath(string relative)
    {
        if (string.IsNullOrWhiteSpace(relative) || Path.IsPathRooted(relative) || relative.IndexOf(':') >= 0)
            throw new InvalidDataException("В конфигурации разрешены только пути внутри клиента: " + relative);
        string path = Path.GetFullPath(Path.Combine(Root, relative.Replace('/', Path.DirectorySeparatorChar)));
        if (!path.StartsWith(Root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Путь выходит за пределы папки клиента: " + relative);
        return path;
    }

    internal static LaunchConfig LoadConfig()
    {
        LaunchConfig config = Json.Deserialize<LaunchConfig>(File.ReadAllText(LocalPath("launch-config.json"), Encoding.UTF8));
        if (config == null || config.classpath == null || config.jvmArgs == null || config.gameArgs == null ||
            !Regex.IsMatch(config.mainClass ?? "", @"^[A-Za-z_$][A-Za-z0-9_$.]+$"))
            throw new InvalidDataException("Повреждена конфигурация запуска launch-config.json.");
        return config;
    }

    internal static void Validate(LaunchConfig config)
    {
        string javaPath = LocalPath(config.java);
        if (!File.Exists(javaPath)) throw new FileNotFoundException("Не найдена встроенная Java. Распакуйте всю папку клиента.", javaPath);
        if (config.classpath.Length == 0) throw new InvalidDataException("Список библиотек пуст.");
        foreach (string entry in config.classpath)
            if (!File.Exists(LocalPath(entry))) throw new FileNotFoundException("Не найден игровой файл: " + entry);
        foreach (string directory in new[] { "game", "game/assets", "game/natives" })
            if (!Directory.Exists(LocalPath(directory))) throw new DirectoryNotFoundException("Не найдена папка: " + directory);
    }

    internal static void WriteJson(string relative, object value)
    {
        string path = LocalPath(relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        File.WriteAllText(path, Json.Serialize(value), Utf8);
    }

    internal static string OfflineUuid(string username)
    {
        byte[] hash;
        using (MD5 md5 = MD5.Create()) hash = md5.ComputeHash(Encoding.UTF8.GetBytes("OfflinePlayer:" + username));
        hash[6] = (byte)((hash[6] & 0x0f) | 0x30);
        hash[8] = (byte)((hash[8] & 0x3f) | 0x80);
        StringBuilder result = new StringBuilder(32);
        foreach (byte value in hash) result.Append(value.ToString("x2", CultureInfo.InvariantCulture));
        return result.ToString();
    }

    // Java argument files use double-quoted tokens and backslash escapes, not Windows argv quoting.
    internal static string ArgFileQuote(string value)
    {
        if (value.IndexOf('\0') >= 0) throw new InvalidDataException("Недопустимый символ в аргументе запуска.");
        return "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n").Replace("\r", "\\r").Replace("\t", "\\t").Replace("\f", "\\f") + "\"";
    }

    internal static string Expand(string value, IDictionary<string, string> replacements)
    {
        foreach (KeyValuePair<string, string> replacement in replacements)
            value = value.Replace("${" + replacement.Key + "}", replacement.Value);
        if (value.IndexOf("${", StringComparison.Ordinal) >= 0)
            throw new InvalidDataException("Неизвестная переменная в конфигурации: " + value);
        return value;
    }
}

internal sealed class LauncherForm : Form
{
    private readonly LaunchConfig config;
    private readonly TextBox username;
    private readonly NumericUpDown memory;
    private readonly ModernButton start;
    private readonly ModernButton skinButton;
    private readonly SkinPreview skinPreview;
    private readonly Label memoryInfo;
    private readonly System.Windows.Forms.Timer memoryTimer;
    private readonly Label status;
    private readonly string autoName;
    private readonly int autoMemory;
    private Process game;
    private StreamWriter log;
    private readonly object logLock = new object();
    private bool waitingForExit;
    private bool hiddenWhilePlaying;
    private Mutex launchMutex;
    private bool mutexHeld;
    internal int ResultCode;

    internal LauncherForm(LaunchConfig config, string autoName, int autoMemory)
    {
        this.config = config;
        this.autoName = autoName;
        this.autoMemory = autoMemory;
        Text = config.title ?? "LARP Client";
        AutoScaleDimensions = new SizeF(96,96);
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(920, 590);
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Brand.Background;
        ForeColor = Color.FromArgb(239,243,247);
        Font = new Font("Segoe UI",10);
        DoubleBuffered = true;
        try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }
        Controls.Add(new BrandView { Left=36,Top=30,Width=30,Height=34,TabStop=false });
        AddLabel("L A R P",78,32,200,30,13,ForeColor).Font=new Font("Segoe UI Semibold",13);
        AddLabel("CLIENT",78,61,160,20,8,Brand.Muted);
        skinPreview = new SkinPreview { Left=46,Top=120,Width=240,Height=285,TabStop=false };
        // SkinPreview (замороженный LauncherFeatures.cs) заливает фон сплошным BackColor —
        // задаём цвет градиента в его вертикальном центре, чтобы блок не выделялся на градиенте.
        skinPreview.BackColor = Brand.GradientColor(120+285/2, ClientSize.Height);
        skinPreview.Reload(); Controls.Add(skinPreview);
        skinButton = new ModernButton { Text="Скин и серверы",Left=36,Top=422,Width=260,Height=40,Font=new Font("Segoe UI",10),TabIndex=4 };
        skinButton.Click += delegate { using(var dialog=new SkinDialog()) { dialog.ShowDialog(this); skinPreview.Reload(); } };
        Controls.Add(skinButton);
        AddLabel("Minecraft "+config.version+"  /  Fabric",36,461,270,24,10,Brand.Muted);
        AddLabel("LARP  /  ЛОКАЛЬНЫЙ ПРОФИЛЬ",36,542,280,22,8,Brand.Muted);
        // Eyebrow «ЛАУНЧЕР» рисуется посимвольно в Paint — TextRenderer не умеет межбуквенный интервал.
        AddLabel("С возвращением",380,76,500,52,30,ForeColor).Font=new Font("Segoe UI Semibold",30);
        AddLabel("Настрой профиль — и возвращайся в игру.",380,139,480,28,10,Brand.Muted);
        AddLabel("Имя игрока",380,196,290,25,10,ForeColor);
        username = new TextBox {Left=16,Top=15,Width=448,MaxLength=16,Font=new Font("Segoe UI",12),BackColor=Brand.Surface,ForeColor=ForeColor,BorderStyle=BorderStyle.None,TabIndex=0,AccessibleName="Имя игрока"};
        Controls.Add(new FieldPanel(username){Left=380,Top=227,Width=484,Height=54,TabIndex=0});
        AddLabel("3–16 символов: латиница, цифры и _",380,289,484,22,9,Brand.Muted);
        AddLabel("Оперативная память",380,337,260,24,10,ForeColor);
        memory = new NumericUpDown {Left=16,Top=14,Width=108,Minimum=2,Maximum=MemoryBudget.MaximumGb,Value=Math.Min(4,MemoryBudget.MaximumGb),Font=new Font("Segoe UI",12),BackColor=Brand.Surface,ForeColor=ForeColor,BorderStyle=BorderStyle.None,TabIndex=1,AccessibleName="Память в гигабайтах"};
        Controls.Add(new FieldPanel(memory){Left=380,Top=371,Width=140,Height=52,TabIndex=1});
        memoryInfo = AddLabel("",540,375,324,48,9,Brand.Muted);
        memoryTimer = new System.Windows.Forms.Timer { Interval=2500 };
        memoryTimer.Tick += delegate { UpdateMemoryInfo(); }; memoryTimer.Start(); UpdateMemoryInfo();
        FormClosed += delegate { memoryTimer.Dispose(); };
        start = new ModernButton {Primary=true,Text="ИГРАТЬ  →",Left=380,Top=449,Width=304,Height=56,Font=new Font("Segoe UI Semibold",12),TabIndex=2};
        start.Click += delegate { StartGame(username.Text.Trim(), Decimal.ToInt32(memory.Value) * 1024); };
        Controls.Add(start);
        ModernButton folder = new ModernButton {Text="Папка игры",Left=696,Top=449,Width=168,Height=56,Font=new Font("Segoe UI",10),TabIndex=3};
        folder.Click += delegate {try {Process.Start(new ProcessStartInfo("explorer.exe","\""+Client.LocalPath("game")+"\""){UseShellExecute=true});}catch(Exception error){status.Text=error.Message;}};
        Controls.Add(folder);
        status = AddLabel("Готов к запуску",380,519,484,26,9,Brand.Accent);
        AddLabel("Серверы с проверкой лицензии требуют вход Microsoft.",380,550,490,24,8,Brand.Muted);
        Paint += delegate(object sender,PaintEventArgs e) {
            // Разделители — градиентные линии: прозрачные по краям, #272E38 в центре.
            e.Graphics.SmoothingMode=System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            DrawDivider(e.Graphics,new Rectangle(334,30,1,528),vertical:true);
            DrawDivider(e.Graphics,new Rectangle(36,515,260,1),vertical:false);
            DrawEyebrow(e.Graphics);
        };
        status.AutoEllipsis=true;
        ToolTip statusTip=new ToolTip(); statusTip.SetToolTip(status,status.Text);
        status.TextChanged+=delegate {statusTip.SetToolTip(status,status.Text);};
        FormClosed+=delegate {statusTip.Dispose();};
        AcceptButton = start;
        ReadSettings();
        Shown += delegate
        {
            if (autoName != null)
            {
                WindowState = FormWindowState.Minimized;
                StartGame(autoName, autoMemory);
            }
        };
        FormClosing += delegate(object sender, FormClosingEventArgs e)
        {
            if (waitingForExit)
            {
                e.Cancel = true;
                hiddenWhilePlaying = true;
                Hide();
            }
        };
    }

    // Фон окна: вертикальный градиент + радиальное свечение Accent за блоком ИГРАТЬ.
    protected override void OnPaintBackground(PaintEventArgs e)
    {
        base.OnPaintBackground(e);
        Brand.FillWindowGradient(e.Graphics,this,ClientRectangle);
        using(var glow=new System.Drawing.Drawing2D.GraphicsPath()) {
            glow.AddEllipse(530-320,477-320,640,640);
            using(var brush=new System.Drawing.Drawing2D.PathGradientBrush(glow)) {
                brush.CenterColor=Color.FromArgb(26,Brand.Accent); brush.SurroundColors=new[]{Color.FromArgb(0,Brand.Accent)};
                e.Graphics.FillPath(brush,glow);
            }
        }
    }
    private void DrawEyebrow(Graphics graphics)
    {
        // Посимвольная отрисовка с фиксированным интервалом 2px между буквами.
        graphics.TextRenderingHint=System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
        using(var font=new Font("Segoe UI Semibold",9))
        using(var brush=new SolidBrush(Brand.Accent))
        {
            float x=380,y=36;
            foreach(char letter in "ЛАУНЧЕР")
            {
                string symbol=letter.ToString();
                graphics.DrawString(symbol,font,brush,x,y);
                x+=graphics.MeasureString(symbol,font).Width+2;
            }
        }
    }
    private void DrawDivider(Graphics graphics,Rectangle bounds,bool vertical)
    {
        using(var brush=new System.Drawing.Drawing2D.LinearGradientBrush(bounds,Color.Black,Color.Black,vertical?System.Drawing.Drawing2D.LinearGradientMode.Vertical:System.Drawing.Drawing2D.LinearGradientMode.Horizontal)) {
            brush.InterpolationColors=new System.Drawing.Drawing2D.ColorBlend(3){Colors=new[]{Color.FromArgb(0,Brand.Divider),Color.FromArgb(255,Brand.Divider),Color.FromArgb(0,Brand.Divider)},Positions=new[]{0f,0.5f,1f}};
            using(var pen=new Pen(brush)) graphics.DrawLine(pen,bounds.Left,bounds.Top,vertical?bounds.Left:bounds.Right,vertical?bounds.Bottom:bounds.Top);
        }
    }

    [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr window,int attribute,ref int value,int size);
    protected override void OnHandleCreated(EventArgs e) {
        base.OnHandleCreated(e);
        try {int enabled=1;DwmSetWindowAttribute(Handle,20,ref enabled,4);} catch(DllNotFoundException) {} catch(EntryPointNotFoundException) {}
    }
    private Label AddLabel(string text, int left, int top, int width, int height, float size, Color color)
    {
        // Прозрачная подложка: метка продолжает градиентный фон формы без прямоугольника.
        Label label = new Label { Text = text, Left = left, Top = top, Width = width, Height = height, ForeColor = color, BackColor = Color.Transparent, Font = new Font("Segoe UI", size), AutoSize = false };
        Controls.Add(label);
        return label;
    }

    internal void PreviewPlaying(){start.Enabled=false;username.Enabled=false;memory.Enabled=false;skinButton.Enabled=false;status.Text="Игра запущена. Ожидаем закрытия Minecraft…";}

    private void UpdateMemoryInfo()
    {
        MemoryBudget.Snapshot info=MemoryBudget.Read();
        memoryInfo.Text=info.TotalMb>0
            ? "ОЗУ: "+Math.Ceiling(info.TotalMb/1024d)+" ГБ • свободно: "+(info.AvailableMb/1024d).ToString("0.0")+" ГБ\nРекомендуется: "+MemoryBudget.RecommendedGb+" ГБ • до "+MemoryBudget.MaximumGb+" ГБ"
            : "ОЗУ не определена\nВыберите от 2 до "+MemoryBudget.MaximumGb+" ГБ";
    }

    private void ReadSettings()
    {
        username.Text = "Player";
        memory.Value = MemoryBudget.RecommendedGb;
        string path = Client.LocalPath("client-settings.json");
        if (!File.Exists(path)) return;
        try
        {
            ClientSettings settings = Client.Json.Deserialize<ClientSettings>(File.ReadAllText(path, Encoding.UTF8));
            if (settings != null)
            {
                if (Regex.IsMatch(settings.username ?? "", "^[A-Za-z0-9_]{3,16}$")) username.Text = settings.username;
                if (settings.memoryMb >= 2048) memory.Value = Math.Max(2, Math.Min(MemoryBudget.MaximumGb, settings.memoryMb / 1024));
            }
        }
        catch { status.Text = "Настройки сброшены. Укажите имя игрока."; }
    }

    private void StartGame(string name, int memoryMb)
    {
        if (waitingForExit) return;
        try
        {
            if (!Regex.IsMatch(name, "^[A-Za-z0-9_]{3,16}$")) throw new InvalidDataException("Имя: 3–16 латинских букв, цифр или символов _.");
            if (memoryMb < 2048 || memoryMb > MemoryBudget.MaximumGb * 1024) throw new InvalidDataException("Память: от 2 до " + MemoryBudget.MaximumGb + " ГБ на этом ПК.");
            Client.Validate(config);
            string mutexName;
            using (MD5 md5 = MD5.Create()) mutexName = "Local\\LarpClient-" + BitConverter.ToString(md5.ComputeHash(Encoding.UTF8.GetBytes(Client.Root.ToLowerInvariant()))).Replace("-", "");
            launchMutex = new Mutex(false, mutexName);
            try { mutexHeld = launchMutex.WaitOne(0); }
            catch (AbandonedMutexException) { mutexHeld = true; }
            if (!mutexHeld) throw new InvalidOperationException("Этот клиент уже запущен. Закройте его перед повторным запуском.");
            Client.WriteJson("client-settings.json", new ClientSettings { username = name, memoryMb = memoryMb });
            string[] paths = new string[config.classpath.Length];
            for (int i = 0; i < paths.Length; i++) paths[i] = Client.LocalPath(config.classpath[i]);
            Dictionary<string, string> replacements = new Dictionary<string, string>
            {
                { "root", Client.Root },
                { "game_directory", Client.LocalPath("game") },
                { "natives_directory", Client.LocalPath("game/natives") },
                { "assets_root", Client.LocalPath("game/assets") },
                { "classpath", string.Join(";", paths) },
                { "auth_player_name", name },
                { "auth_uuid", Client.OfflineUuid(name) },
                { "memory_mb", memoryMb.ToString(CultureInfo.InvariantCulture) }
            };
            List<string> arguments = new List<string> { "-Xms512M", "-Xmx" + memoryMb.ToString(CultureInfo.InvariantCulture) + "M" };
            foreach (string item in config.jvmArgs) arguments.Add(Client.Expand(item, replacements));
            arguments.Add(config.mainClass);
            foreach (string item in config.gameArgs) arguments.Add(Client.Expand(item, replacements));
            Directory.CreateDirectory(Client.LocalPath("logs"));
            string suffix = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture);
            string argFile = Client.LocalPath("logs/launch-" + suffix + ".args");
            StringBuilder argumentText = new StringBuilder();
            foreach (string argument in arguments) argumentText.AppendLine(Client.ArgFileQuote(argument));
            File.WriteAllText(argFile, argumentText.ToString(), Client.Utf8);
            string logPath = Client.LocalPath("logs/game-" + suffix + ".log");
            log = new StreamWriter(logPath, false, Client.Utf8) { AutoFlush = true };
            LogLine("LARP Client / Minecraft " + config.version + " / " + DateTime.Now.ToString("s"));
            game = new Process();
            game.StartInfo = new ProcessStartInfo(Client.LocalPath(config.java), "@\"" + argFile + "\"")
            {
                WorkingDirectory = Client.LocalPath("game"),
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            foreach (string variable in new[] { "_JAVA_OPTIONS", "JAVA_TOOL_OPTIONS", "JDK_JAVA_OPTIONS", "CLASSPATH" })
                game.StartInfo.EnvironmentVariables.Remove(variable);
            game.OutputDataReceived += delegate(object sender, DataReceivedEventArgs e) { if (e.Data != null) LogLine(e.Data); };
            game.ErrorDataReceived += delegate(object sender, DataReceivedEventArgs e) { if (e.Data != null) LogLine(e.Data); };
            if (!game.Start()) throw new InvalidOperationException("Не удалось запустить встроенную Java.");
            waitingForExit = true;
            game.BeginOutputReadLine();
            game.BeginErrorReadLine();
            Client.WriteJson("logs/last-launch.json", new { pid = game.Id, javaPID = game.Id, launcherPID = Process.GetCurrentProcess().Id, version = config.version, username = name, memoryMb = memoryMb, log = logPath, startedAt = DateTime.UtcNow.ToString("o") });
            start.Enabled = false;
            username.Enabled = false;
            memory.Enabled = false;
            skinButton.Enabled = false;
            status.Text = "Игра запущена. Ожидаем закрытия Minecraft…";
            WindowState = FormWindowState.Minimized;
            ThreadPool.QueueUserWorkItem(delegate
            {
                game.WaitForExit();
                int exit = game.ExitCode;
                LogLine("Minecraft завершён. Код: " + exit.ToString(CultureInfo.InvariantCulture));
                lock (logLock) { log.Dispose(); log = null; }
                try
                {
                    BeginInvoke((Action)delegate { GameExited(exit, logPath); });
                }
                catch (InvalidOperationException) { }
            });
        }
        catch (Exception error)
        {
            ResultCode = 1;
            ReleaseLaunchMutex();
            lock (logLock) { if (log != null) { log.WriteLine(error.ToString()); log.Dispose(); log = null; } }
            status.Text = error.Message;
            try { Client.WriteJson("logs/launcher-error.json", new { error = error.Message, at = DateTime.UtcNow.ToString("o") }); }
            catch { }
            if (autoName != null) { waitingForExit = false; Close(); }
            else MessageBox.Show(this, error.Message, "Ошибка запуска", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void LogLine(string message)
    {
        lock (logLock) { if (log != null) log.WriteLine(message); }
    }

    private void GameExited(int exitCode, string logPath)
    {
        waitingForExit = false;
        ReleaseLaunchMutex();
        ResultCode = exitCode == 0 ? 0 : 1;
        try { Client.WriteJson("logs/last-exit.json", new { exitCode = exitCode, log = logPath, exitedAt = DateTime.UtcNow.ToString("o") }); }
        catch { }
        game.Dispose();
        game = null;
        start.Enabled = true;
        username.Enabled = true;
        memory.Enabled = true;
        skinButton.Enabled = true;
        status.Text = exitCode == 0 ? "Игра закрыта. Можно запустить снова." : "Игра завершилась с ошибкой. Журнал: " + Path.GetFileName(logPath);
        if (autoName != null || hiddenWhilePlaying) { Close(); return; }
        WindowState = FormWindowState.Normal;
        Activate();
        if (exitCode != 0) MessageBox.Show(this, "Minecraft завершился с кодом " + exitCode.ToString(CultureInfo.InvariantCulture) + ".\n\nЖурнал:\n" + logPath, "Ошибка Minecraft", MessageBoxButtons.OK, MessageBoxIcon.Error);
    }

    private void ReleaseLaunchMutex()
    {
        if (launchMutex == null) return;
        if (mutexHeld) launchMutex.ReleaseMutex();
        launchMutex.Dispose();
        launchMutex = null;
        mutexHeld = false;
    }
}

internal static class Brand
{
    internal static readonly Color Background = Color.FromArgb(12, 16, 22);        // #0C1016, верх вертикального градиента окна
    internal static readonly Color BackgroundBottom = Color.FromArgb(19, 26, 35);  // #131A23, низ градиента окна
    internal static readonly Color Surface = Color.FromArgb(23, 29, 38);           // #171D26
    internal static readonly Color SurfaceHover = Color.FromArgb(32, 40, 51);      // #202833
    internal static readonly Color SurfacePressed = Color.FromArgb(37, 48, 64);    // #253040
    internal static readonly Color FieldBorder = Color.FromArgb(44, 53, 66);       // #2C3542
    internal static readonly Color Divider = Color.FromArgb(39, 46, 55);           // #272E38
    internal static readonly Color Muted = Color.FromArgb(152, 162, 176);          // #98A2B0
    internal static readonly Color Accent = Color.FromArgb(145, 237, 194);         // #91EDC2
    internal static readonly Color AccentLight = Color.FromArgb(165, 243, 207);    // #A5F3CF, верх градиента primary-кнопки
    internal static readonly Color AccentDark = Color.FromArgb(123, 220, 175);     // #7BDCAF, низ градиента primary-кнопки
    // Фоновый градиент окна строится в координатах клиентского прямоугольника формы:
    // кисть живёт в системе координат окна, а контролы заливаются прямоугольником,
    // смещённым на их позицию в окне — подложки продолжают градиент без стыков (спек OD-2).
    // Важно: brush.Transform не используем — в GDI+ он задаёт саму ориентацию градиента.
    internal static System.Drawing.Drawing2D.LinearGradientBrush WindowGradientBrush(Form form)
    {
        Rectangle window = form.ClientRectangle;
        return new System.Drawing.Drawing2D.LinearGradientBrush(new Rectangle(window.X, window.Y, Math.Max(window.Width, 1), Math.Max(window.Height, 1)), Background, BackgroundBottom, System.Drawing.Drawing2D.LinearGradientMode.Vertical);
    }
    internal static void FillWindowGradient(Graphics graphics, Control control, Rectangle bounds)
    {
        Form form = control.FindForm();
        if(form == null || control == form)
        {
            using(var brush = WindowGradientBrush(form)) graphics.FillRectangle(brush, bounds);
            return;
        }
        Point origin = form.PointToClient(control.Parent == null ? control.Location : control.Parent.PointToScreen(control.Location));
        using(var brush = WindowGradientBrush(form)) graphics.FillRectangle(brush, origin.X + bounds.X, origin.Y + bounds.Y, bounds.Width, bounds.Height);
    }
    internal static System.Drawing.Drawing2D.GraphicsPath Round(RectangleF r, float radius)
    {
        var p = new System.Drawing.Drawing2D.GraphicsPath(); float d = radius * 2;
        p.AddArc(r.X,r.Y,d,d,180,90); p.AddArc(r.Right-d,r.Y,d,d,270,90);
        p.AddArc(r.Right-d,r.Bottom-d,d,d,0,90); p.AddArc(r.X,r.Bottom-d,d,d,90,90); p.CloseFigure(); return p;
    }
    internal static Color Lighten(Color color,float amount){return Color.FromArgb(color.A,color.R+(int)((255-color.R)*amount),color.G+(int)((255-color.G)*amount),color.B+(int)((255-color.B)*amount));}
    internal static Color Darken(Color color,float amount){return Color.FromArgb(color.A,(int)(color.R*(1-amount)),(int)(color.G*(1-amount)),(int)(color.B*(1-amount)));}
    internal static Color GradientColor(int y,int height)
    {
        float t=height<=0?0:Math.Max(0f,Math.Min(1f,y/(float)height));
        return Color.FromArgb((int)Math.Round(Background.R+(BackgroundBottom.R-Background.R)*t),(int)Math.Round(Background.G+(BackgroundBottom.G-Background.G)*t),(int)Math.Round(Background.B+(BackgroundBottom.B-Background.B)*t));
    }
    internal static void Logo(Graphics g, RectangleF bounds, Color color)
    {
        float[][] data = {
            new float[]{768,95,646,307,709,307,767,207,951,525,984,471},
            new float[]{381,319,499,524,531,470,473,375,843,375,812,320},
            new float[]{381,754,620,754,589,700,476,700,662,391,599,391},
            new float[]{553,607,767,967,887,770,824,770,766,862,587,550},
            new float[]{693,699,724,754,1150,754,1037,557,1003,610,1056,699},
            new float[]{918,319,949,375,1065,375,876,681,940,681,1158,319}
        };
        float scale = Math.Min(bounds.Width/777f,bounds.Height/872f);
        float x = bounds.X+(bounds.Width-777*scale)/2, y = bounds.Y+(bounds.Height-872*scale)/2;
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        using(var brush = new SolidBrush(color)) foreach(var a in data) {
            PointF[] points = new PointF[a.Length/2];
            for(int i=0;i<points.Length;i++) points[i]=new PointF(x+(a[i*2]-381)*scale,y+(a[i*2+1]-95)*scale);
            g.FillPolygon(brush,points);
        }
    }
    internal static Bitmap Image(int width, int height, bool solid)
    {
        var b = new Bitmap(width,height); using(var g=Graphics.FromImage(b)) {
            g.Clear(solid ? Color.FromArgb(10,12,16) : Color.Transparent);
            float pad=Math.Min(width,height)*0.12f;
            Logo(g,new RectangleF(pad,pad,width-pad*2,height-pad*2),Color.White);
        } return b;
    }
    internal static void ExportAssets(string directory)
    {
        Directory.CreateDirectory(directory);
        foreach(int size in new[]{16,24,32,48,64,128,256,512}) using(var b=Image(size,size,false)) b.Save(Path.Combine(directory,"logo-"+size+".png"),System.Drawing.Imaging.ImageFormat.Png);
        using(var stream=new FileStream(Path.Combine(directory,"larp.ico"),FileMode.Create)) using(var writer=new BinaryWriter(stream)) {
            int[] sizes={16,24,32,48,64,128,256}; var images=new List<byte[]>();
            foreach(int size in sizes) using(var b=Image(size,size,true)) using(var m=new MemoryStream()) {b.Save(m,System.Drawing.Imaging.ImageFormat.Png);images.Add(m.ToArray());}
            writer.Write((ushort)0);writer.Write((ushort)1);writer.Write((ushort)sizes.Length);int offset=6+16*sizes.Length;
            for(int i=0;i<sizes.Length;i++){writer.Write((byte)(sizes[i]==256?0:sizes[i]));writer.Write((byte)(sizes[i]==256?0:sizes[i]));writer.Write((byte)0);writer.Write((byte)0);writer.Write((ushort)1);writer.Write((ushort)32);writer.Write(images[i].Length);writer.Write(offset);offset+=images[i].Length;}
            foreach(var bytes in images) writer.Write(bytes);
        }
    }
}
internal sealed class BrandView : Control
{
    internal BrandView(){SetStyle(ControlStyles.UserPaint|ControlStyles.AllPaintingInWmPaint|ControlStyles.OptimizedDoubleBuffer,true);BackColor=Brand.Background;}
    protected override void OnPaintBackground(PaintEventArgs e)
    {
        // Подложка продолжает градиент формы, чтобы вокруг логотипа не было видно прямоугольника.
        if(FindForm() is LauncherForm) Brand.FillWindowGradient(e.Graphics,this,ClientRectangle);
        else e.Graphics.Clear(BackColor);
    }
    protected override void OnPaint(PaintEventArgs e){Brand.Logo(e.Graphics,ClientRectangle,Color.White);}
}
internal sealed class ModernButton : Control, IButtonControl
{
    internal bool Primary;
    private bool hovered, pressed, isDefault;
    public DialogResult DialogResult { get; set; }
    internal ModernButton()
    {
        SetStyle(ControlStyles.UserPaint|ControlStyles.AllPaintingInWmPaint|ControlStyles.OptimizedDoubleBuffer|ControlStyles.ResizeRedraw|ControlStyles.Selectable|ControlStyles.StandardClick,true);
        BackColor=Brand.Background; ForeColor=Color.White; Cursor=Cursors.Hand; TabStop=true; AccessibleRole=AccessibleRole.PushButton;
    }
    public void NotifyDefault(bool value){isDefault=value;Invalidate();}
    public void PerformClick(){if(Enabled && Visible) OnClick(EventArgs.Empty);}
    protected override void OnClick(EventArgs e){base.OnClick(e);if(DialogResult!=DialogResult.None && FindForm()!=null)FindForm().DialogResult=DialogResult;}
    protected override bool IsInputKey(Keys keyData){return keyData==Keys.Space || base.IsInputKey(keyData);}
    protected override void OnKeyDown(KeyEventArgs e){if(e.KeyCode==Keys.Space){pressed=true;Invalidate();e.Handled=true;}base.OnKeyDown(e);}
    protected override void OnKeyUp(KeyEventArgs e){if(e.KeyCode==Keys.Space){bool click=pressed;pressed=false;Invalidate();if(click)PerformClick();e.Handled=true;}base.OnKeyUp(e);}
    protected override void OnMouseEnter(EventArgs e){hovered=true;Invalidate();base.OnMouseEnter(e);}
    protected override void OnMouseLeave(EventArgs e){hovered=false;pressed=false;Invalidate();base.OnMouseLeave(e);}
    protected override void OnMouseDown(MouseEventArgs e){if(e.Button==MouseButtons.Left){pressed=true;Focus();Invalidate();}base.OnMouseDown(e);}
    protected override void OnMouseUp(MouseEventArgs e){pressed=false;Invalidate();base.OnMouseUp(e);}
    protected override void OnGotFocus(EventArgs e){Invalidate();base.OnGotFocus(e);}
    protected override void OnLostFocus(EventArgs e){pressed=false;Invalidate();base.OnLostFocus(e);}
    protected override void OnEnabledChanged(EventArgs e){pressed=false;hovered=false;Invalidate();base.OnEnabledChanged(e);}
    protected override void OnPaintBackground(PaintEventArgs e)
    {
        // Подложка продолжает градиент формы, чтобы под кнопкой не было видно прямоугольника.
        var form = FindForm();
        if(form is LauncherForm) Brand.FillWindowGradient(e.Graphics,this,ClientRectangle);
        else e.Graphics.Clear(Parent==null?BackColor:Parent.BackColor);
    }
    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.SmoothingMode=System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        var bounds=new RectangleF(1,1,Width-3,Height-3);
        if(Primary && Enabled)
        {
            // Мягкая тень под primary-кнопкой: рисуется до заливки.
            using(var shadow=Brand.Round(new RectangleF(1,4,Width-3,Height-3),14))using(var b=new SolidBrush(Color.FromArgb(89,Color.Black)))e.Graphics.FillPath(b,shadow);
            Color top=hovered?Brand.Lighten(Brand.AccentLight,0.08f):Brand.AccentLight, bottom=hovered?Brand.Lighten(Brand.AccentDark,0.08f):Brand.AccentDark;
            if(pressed){top=Brand.Darken(top,0.12f);bottom=Brand.Darken(bottom,0.12f);}
            using(var p=Brand.Round(bounds,14))using(var b=new System.Drawing.Drawing2D.LinearGradientBrush(new RectangleF(bounds.X,bounds.Y,bounds.Width,bounds.Height),top,bottom,System.Drawing.Drawing2D.LinearGradientMode.Vertical))e.Graphics.FillPath(b,p);
        }
        else
        {
            Color fill=!Enabled?Color.FromArgb(43,57,51):pressed?Brand.SurfacePressed:hovered?Brand.SurfaceHover:Brand.Surface;
            using(var p=Brand.Round(bounds,12))using(var b=new SolidBrush(fill))e.Graphics.FillPath(b,p);
        }
        TextRenderer.DrawText(e.Graphics,Text,Font,ClientRectangle,Enabled?(Primary?Color.FromArgb(14,31,24):Color.White):Brand.Muted,TextFormatFlags.HorizontalCenter|TextFormatFlags.VerticalCenter|TextFormatFlags.EndEllipsis);
        if(Enabled && Focused)using(var p=Brand.Round(new RectangleF(4,4,Width-9,Height-9),9))using(var pen=new Pen(Primary?Color.FromArgb(48,108,79):Brand.Accent))e.Graphics.DrawPath(pen,p);
        else if(Enabled && isDefault && !Primary)using(var p=Brand.Round(bounds,12))using(var pen=new Pen(Brand.Accent))e.Graphics.DrawPath(pen,p);
    }
}
internal sealed class FieldPanel : Panel
{
    private Control input;
    internal FieldPanel(Control child){input=child;BackColor=Brand.Background;Controls.Add(child);child.Enter+=delegate{Invalidate();};child.Leave+=delegate{Invalidate();};SetStyle(ControlStyles.OptimizedDoubleBuffer|ControlStyles.UserPaint|ControlStyles.AllPaintingInWmPaint,true);}
    protected override void OnPaintBackground(PaintEventArgs e)
    {
        // Подложка продолжает градиент формы, чтобы под полем не было видно прямоугольника.
        if(FindForm() is LauncherForm) Brand.FillWindowGradient(e.Graphics,this,ClientRectangle);
        else base.OnPaintBackground(e);
    }
    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.SmoothingMode=System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        using(var p=Brand.Round(new RectangleF(1,1,Width-3,Height-3),12))
        {
            using(var b=new SolidBrush(Brand.Surface))e.Graphics.FillPath(b,p);
            using(var pen=new Pen(input.ContainsFocus?Brand.Accent:Brand.FieldBorder,input.ContainsFocus?1.5f:1f))e.Graphics.DrawPath(pen,p);
        }
    }
}
