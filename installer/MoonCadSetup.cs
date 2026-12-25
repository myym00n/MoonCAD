using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: AssemblyTitle("MoonCAD Setup")]
[assembly: AssemblyProduct("MoonCAD")]
#if AUTOCAD2020 || AUTOCAD2022
[assembly: AssemblyVersion("1.2.18.0")]
[assembly: AssemblyFileVersion("1.2.18.0")]
#else
[assembly: AssemblyVersion("1.2.10.0")]
[assembly: AssemblyFileVersion("1.2.10.0")]
#endif
[assembly: AssemblyCopyright("Copyright (c) 2026 myym00n (https://github.com/myym00n/MoonCAD)")]

internal static class MoonCadSetup
{
    private const string AppKey = "FacadePanels";
#if AUTOCAD2020
    private const string AutoCadYear = "2020";
    private const string AutoCadSeries = "R23.1";
    private const string ProductId = "ACAD-3001";
#elif AUTOCAD2022
    private const string AutoCadYear = "2022";
    private const string AutoCadSeries = "R24.1";
    private const string ProductId = "ACAD-5101";
#else
    private const string AutoCadYear = "2025";
    private const string AutoCadSeries = "R25.0";
    private const string ProductId = "ACAD-8101";
#endif
#if AUTOCAD2020 || AUTOCAD2022
    private const string Title = "MoonCAD Setup Preview";
#else
    private const string Title = "MoonCAD Setup";
#endif
    private const string AutoCadKey = @"SOFTWARE\Autodesk\AutoCAD\" + AutoCadSeries;
    private static readonly string PluginParent = GetInstallRoot();
    private static readonly Version PayloadVersion = Assembly.GetExecutingAssembly().GetName().Version;
    private static readonly string Version = PayloadVersion.ToString(3);

    private static string GetInstallRoot()
    {
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Autodesk", AppKey);
#if AUTOCAD2020 || AUTOCAD2022
        root = Path.Combine(root, "AutoCAD" + AutoCadYear);
#endif
        return root;
    }

    [STAThread]
    private static int Main(string[] args)
    {
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        if (args.Length != 1 || (args[0] != "--install" && args[0] != "--update" && args[0] != "--disable"))
        {
            ShowInstaller();
            return 0;
        }
        bool disable = args[0] == "--disable";
        try
        {
            using (var identity = WindowsIdentity.GetCurrent())
                if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
                    throw new InvalidOperationException("Run the installer using the buttons in its main window. / Запустите установку кнопкой в главном окне.");
            CheckAutoCadClosed();
            using (var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
                Install(machine, AutoCadKey, PluginParent, args[0]);
            MessageBox.Show(disable ? "Autoload disabled. / Автозагрузка отключена."
                : "Installed. Start AutoCAD " + AutoCadYear + " and open a drawing. / Установлено. Запустите AutoCAD " + AutoCadYear + " и откройте чертёж.",
                Title, MessageBoxButtons.OK, MessageBoxIcon.Information);
            return 0;
        }
        catch (Exception error)
        {
            MessageBox.Show(error.Message, Title, MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }
    }

    private static void ShowInstaller()
    {
        using (var form = new Form())
        using (var heading = new Label())
        using (var details = new Label())
        using (var controls = new FlowLayoutPanel())
        using (var install = new Button())
        using (var update = new Button())
        using (var disable = new Button())
        {
            Version installed;
            using (var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
                installed = InstalledVersion(machine, AutoCadKey, ProductKeys(machine, AutoCadKey), PluginParent);
            form.Text = Title;
            form.Font = new Font("Segoe UI", 10);
            form.AutoScaleMode = AutoScaleMode.Dpi;
            form.StartPosition = FormStartPosition.CenterScreen;
            form.Padding = new Padding(18);
            form.ClientSize = new Size(560, 255);
            form.MinimumSize = new Size(560, 285);
            heading.Text = "MoonCAD " + Version + "  ·  AutoCAD " + AutoCadYear;
            heading.Dock = DockStyle.Top;
            heading.Height = 40;
            heading.Font = new Font(form.Font.FontFamily, 15, FontStyle.Bold);
            details.Text = "Close AutoCAD first. Setup installs the plug-in locally and registers autoload. Windows will ask for administrator approval.\r\n\r\n"
                + "Закройте AutoCAD. Установщик добавит плагин и настроит автозагрузку. Windows запросит права администратора.";
#if AUTOCAD2020 || AUTOCAD2022
            details.Text = "Unstable preview / Нестабильная версия\r\n\r\n" + details.Text;
#endif
            details.Dock = DockStyle.Fill;
            controls.Dock = DockStyle.Bottom;
            controls.Height = 45;
            install.Text = "Install / Установить";
            update.Text = installed == PayloadVersion ? "Reinstall / Переустановить" : "Update / Обновить";
            disable.Text = "Disable / Отключить";
            update.Enabled = installed != null && installed <= PayloadVersion;
            foreach (var button in installed == null ? new[] { install, disable } : new[] { update, disable })
            {
                button.AutoSize = true;
                button.Padding = new Padding(8, 3, 8, 3);
                controls.Controls.Add(button);
            }
            install.Click += delegate { RunElevated(form, "--install"); };
            update.Click += delegate { RunElevated(form, "--update"); };
            disable.Click += delegate { RunElevated(form, "--disable"); };
            form.Controls.Add(details);
            form.Controls.Add(controls);
            form.Controls.Add(heading);
            form.AcceptButton = installed == null ? install : update;
            Application.Run(form);
        }
    }

    private static void RunElevated(Form form, string option)
    {
        try
        {
            CheckAutoCadClosed();
            using (var process = Process.Start(new ProcessStartInfo
            {
                FileName = Application.ExecutablePath, Arguments = option,
                Verb = "runas", UseShellExecute = true
            }))
            {
                if (process != null)
                {
                    process.WaitForExit();
                    if (process.ExitCode == 0) form.Close();
                }
            }
        }
        catch (Win32Exception error)
        {
            if (error.NativeErrorCode != 1223) MessageBox.Show(form, error.Message, Title);
        }
        catch (InvalidOperationException error) { MessageBox.Show(form, error.Message, Title); }
    }

    private static void CheckAutoCadClosed()
    {
        var running = Process.GetProcessesByName("acad").Concat(Process.GetProcessesByName("accoreconsole")).ToArray();
        foreach (var process in running) process.Dispose();
        if (running.Length != 0)
            throw new InvalidOperationException("Close AutoCAD and try again. / Закройте AutoCAD и повторите.");
    }

    private static string[] ProductKeys(RegistryKey machine, string autoCadKey)
    {
        using (var release = machine.OpenSubKey(autoCadKey))
            return release == null ? new string[0] : release.GetSubKeyNames()
                .Where(name => Regex.IsMatch(name, @"\A" + ProductId + @"(?::[0-9A-F]+)?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                .ToArray();
    }

    private static string ApplicationPath(string autoCadKey, string product)
    {
        return autoCadKey + "\\" + product + @"\Applications";
    }

    private static Version InstalledVersion(RegistryKey machine, string autoCadKey, string[] products, string pluginParent)
    {
        Version newest = null;
        foreach (var product in products)
        {
            using (var entry = machine.OpenSubKey(ApplicationPath(autoCadKey, product) + "\\" + AppKey))
            {
                if (entry == null) continue;
                string loader = entry.GetValue("LOADER") as string;
                if (!IsMoonCadLoader(loader, pluginParent) || !File.Exists(loader)) continue;
                try
                {
                    var version = AssemblyName.GetAssemblyName(loader).Version;
                    if (version != null && (newest == null || version > newest)) newest = version;
                }
                catch (BadImageFormatException) { }
                catch (IOException) { }
            }
        }
        return newest;
    }

    private static void Install(RegistryKey machine, string autoCadKey, string pluginParent, string operation)
    {
        bool disable = operation == "--disable";
        var products = ProductKeys(machine, autoCadKey);
        if (products.Length == 0)
            throw new InvalidOperationException("AutoCAD " + AutoCadYear + " x64 was not found. / AutoCAD " + AutoCadYear + " x64 не найден.");
        foreach (var product in products)
            using (var entry = machine.OpenSubKey(ApplicationPath(autoCadKey, product) + "\\" + AppKey))
                if (entry != null && !IsMoonCadLoader(entry.GetValue("LOADER") as string, pluginParent))
                    throw new InvalidOperationException("An unrelated AutoCAD entry uses the same registration name. / Имя регистрации занято другим плагином.");

        if (!disable)
        {
            Version installed = InstalledVersion(machine, autoCadKey, products, pluginParent);
            if (installed != null && installed > PayloadVersion)
                throw new InvalidOperationException("A newer MoonCAD version is installed. / Уже установлена более новая версия MoonCAD.");
            if (operation == "--update" && installed == null)
                throw new InvalidOperationException("MoonCAD was not found. Use Install. / MoonCAD не найден. Нажмите «Установить».");
        }

        var loader = Path.Combine(pluginParent, Version, "FacadePanels.dll");
        string[] commands = disable ? new string[0] : ReadCommands();
        if (!disable) WritePlugin(loader);
        foreach (var product in products)
        {
            var location = ApplicationPath(autoCadKey, product);
            using (var applications = disable ? machine.OpenSubKey(location, true) : machine.CreateSubKey(location))
            {
                if (applications == null) continue;
                if (disable)
                {
                    applications.DeleteSubKeyTree(AppKey, false);
                    continue;
                }
                using (var app = applications.CreateSubKey(AppKey))
                {
                    app.SetValue("DESCRIPTION", "MoonCAD " + Version, RegistryValueKind.String);
                    app.SetValue("LOADER", loader, RegistryValueKind.String);
                    app.SetValue("MANAGED", 1, RegistryValueKind.DWord);
                    using (var commandKey = app.CreateSubKey("Commands"))
                        foreach (var command in commands) commandKey.SetValue(command, command, RegistryValueKind.String);
                    // Startup (2), command invocation (4), and explicit load request (8).
                    app.SetValue("LOADCTRLS", 14, RegistryValueKind.DWord);
                }
            }
        }
    }

    private static bool IsMoonCadLoader(string loader, string pluginParent)
    {
        if (string.IsNullOrEmpty(loader) || !Path.IsPathRooted(loader)) return false;
        return Path.GetFullPath(loader).StartsWith(pluginParent + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            && string.Equals(Path.GetFileName(loader), "FacadePanels.dll", StringComparison.OrdinalIgnoreCase);
    }

    private static string[] ReadCommands()
    {
        using (var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("MoonCAD.Commands"))
        using (var reader = new StreamReader(stream, Encoding.UTF8))
            return reader.ReadToEnd().Split(new[] {'\r', '\n'}, StringSplitOptions.RemoveEmptyEntries);
    }

    private static void WritePlugin(string loader)
    {
        var directory = Path.GetDirectoryName(loader);
        Directory.CreateDirectory(directory);
        var temporary = Path.Combine(directory, "MoonCAD-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var payload = Assembly.GetExecutingAssembly().GetManifestResourceStream("MoonCAD.Payload"))
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                payload.CopyTo(output);
            if (AssemblyName.GetAssemblyName(temporary).Version.ToString(3) != Version)
                throw new InvalidDataException("Installer payload version mismatch. / Версия сборки не совпадает.");
#if AUTOCAD2020 || AUTOCAD2022
            using (var license = Assembly.GetExecutingAssembly().GetManifestResourceStream("MoonCAD.License"))
            using (var destination = File.Create(Path.Combine(directory, "LICENSE")))
                license.CopyTo(destination);
#endif
            if (File.Exists(loader)) File.Replace(temporary, loader, null);
            else File.Move(temporary, loader);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
