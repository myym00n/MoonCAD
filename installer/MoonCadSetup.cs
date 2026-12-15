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
[assembly: AssemblyVersion("1.2.10.0")]
[assembly: AssemblyFileVersion("1.2.10.0")]

internal static class MoonCadSetup
{
    private const string Title = "MoonCAD Setup";
    private const string AppKey = "FacadePanels";
    private const string AutoCadKey = @"SOFTWARE\Autodesk\AutoCAD\R25.0";
    private static readonly string PluginParent = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Autodesk", "FacadePanels");
    private static readonly string Version = Assembly.GetExecutingAssembly().GetName().Version.ToString(3);

    [STAThread]
    private static int Main(string[] args)
    {
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        if (args.Length != 1 || (args[0] != "--install" && args[0] != "--disable"))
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
            Install(disable);
            MessageBox.Show(disable ? "Autoload disabled. / Автозагрузка отключена."
                : "Installed. Start AutoCAD 2025 and open a drawing. / Установлено. Запустите AutoCAD 2025 и откройте чертёж.",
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
        using (var disable = new Button())
        {
            form.Text = Title;
            form.Font = new Font("Segoe UI", 10);
            form.AutoScaleMode = AutoScaleMode.Dpi;
            form.StartPosition = FormStartPosition.CenterScreen;
            form.Padding = new Padding(18);
            form.ClientSize = new Size(506, 230);
            form.MinimumSize = new Size(460, 245);
            heading.Text = "MoonCAD " + Version + "  ·  AutoCAD 2025";
            heading.Dock = DockStyle.Top;
            heading.Height = 40;
            heading.Font = new Font(form.Font.FontFamily, 15, FontStyle.Bold);
            details.Text = "Close AutoCAD first. Setup installs the plug-in locally and registers autoload. Windows will ask for administrator approval.\r\n\r\n"
                + "Закройте AutoCAD. Установщик добавит плагин и настроит автозагрузку. Windows запросит права администратора.";
            details.Dock = DockStyle.Fill;
            controls.Dock = DockStyle.Bottom;
            controls.Height = 45;
            install.Text = "Install / Установить";
            disable.Text = "Disable / Отключить";
            foreach (var button in new[] { install, disable })
            {
                button.AutoSize = true;
                button.Padding = new Padding(8, 3, 8, 3);
                controls.Controls.Add(button);
            }
            install.Click += delegate { RunElevated(form, "--install"); };
            disable.Click += delegate { RunElevated(form, "--disable"); };
            form.Controls.Add(details);
            form.Controls.Add(controls);
            form.Controls.Add(heading);
            form.AcceptButton = install;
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
        var running = Process.GetProcessesByName("acad");
        foreach (var process in running) process.Dispose();
        if (running.Length != 0)
            throw new InvalidOperationException("Close AutoCAD and try again. / Закройте AutoCAD и повторите.");
    }

    private static void Install(bool disable)
    {
        using (var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
        using (var release = machine.OpenSubKey(AutoCadKey))
        {
            var products = release == null ? new string[0]
                : release.GetSubKeyNames().Where(name => Regex.IsMatch(name, @"\AACAD-8101(?::[0-9A-F]+)?\z")).ToArray();
            if (products.Length == 0)
                throw new InvalidOperationException("AutoCAD 2025 x64 was not found. / AutoCAD 2025 x64 не найден.");
            foreach (var product in products)
                using (var entry = machine.OpenSubKey(AutoCadKey + "\\" + product + @"\Applications\" + AppKey))
                    if (entry != null && !IsMoonCadLoader(entry.GetValue("LOADER") as string))
                        throw new InvalidOperationException("An unrelated AutoCAD entry uses the same registration name. / Имя регистрации занято другим плагином.");

            var loader = Path.Combine(PluginParent, Version, "FacadePanels.dll");
            string[] commands = disable ? new string[0] : ReadCommands();
            if (!disable) WritePlugin(loader);
            foreach (var product in products)
            {
                var location = AutoCadKey + "\\" + product + @"\Applications";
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
                        app.SetValue("LOADCTRLS", 14, RegistryValueKind.DWord);
                    }
                }
            }
        }
    }

    private static bool IsMoonCadLoader(string loader)
    {
        if (string.IsNullOrEmpty(loader) || !Path.IsPathRooted(loader)) return false;
        return Path.GetFullPath(loader).StartsWith(PluginParent + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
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
            if (File.Exists(loader)) File.Replace(temporary, loader, null);
            else File.Move(temporary, loader);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
