#if !NETFRAMEWORK
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows.Forms;
using Autodesk.AutoCAD.Runtime;
using Acad = Autodesk.AutoCAD.ApplicationServices.Core.Application;

namespace FacadePanels
{
    public partial class Commands
    {
        [CommandMethod("FPUNINSTALL")]
        public void UninstallMoonCad()
        {
            var answer = MessageBox.Show(Ui.Text(
                "Удалить установленные версии MoonCAD, его настройки и автозагрузку? Сохрани чертежи и закрой AutoCAD, чтобы завершить удаление.",
                "Remove installed versions of MoonCAD, its preferences and autoload entries? Save your drawings and close AutoCAD to finish."),
                "MoonCAD", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
            if (answer != DialogResult.Yes) return;

            try
            {
                string system = Environment.GetFolderPath(Environment.SpecialFolder.System);
                string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                string roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
                string script = $"$acadProcess = {Environment.ProcessId}; $local = {PowerShellLiteral(local)}; $roaming = {PowerShellLiteral(roaming)};\n" + UninstallScript;
                string encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
                using var process = Process.Start(new ProcessStartInfo
                {
                    FileName = Path.Combine(system, "WindowsPowerShell", "v1.0", "powershell.exe"),
                    Arguments = "-NoProfile -WindowStyle Hidden -EncodedCommand " + encoded,
                    Verb = "runas",
                    UseShellExecute = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                });
                Acad.DocumentManager.MdiActiveDocument?.Editor.WriteMessage(Ui.Text(
                    "\nУдаление MoonCAD запланировано. Сохрани чертежи и закрой все окна AutoCAD.",
                    "\nMoonCAD removal is scheduled. Save your drawings and close all AutoCAD windows."));
            }
            catch (Win32Exception error) when (error.NativeErrorCode == 1223) { }
            catch (System.Exception error) when (error is Win32Exception || error is InvalidOperationException)
            {
                Acad.DocumentManager.MdiActiveDocument?.Editor.WriteMessage(Ui.Text(
                    "\nНе удалось запустить удаление MoonCAD. ", "\nCould not start MoonCAD removal. ") + error.Message);
            }
        }

        private static string PowerShellLiteral(string value) => "'" + value.Replace("'", "''") + "'";

        private const string UninstallScript = """
            $ErrorActionPreference = 'Stop'
            Add-Type -AssemblyName System.Windows.Forms

            function Get-PlainDirectory($path) {
                if (!(Test-Path -LiteralPath $path -PathType Container)) { return }
                $directory = Get-Item -LiteralPath $path -Force
                if ($directory.Attributes -band [IO.FileAttributes]::ReparsePoint) {
                    throw "MoonCAD: the installation path is a link: $path"
                }
                $directory
            }

            function Remove-EmptyDirectory($directory) {
                if ($directory -and !(Get-ChildItem -LiteralPath $directory.FullName -Force | Select-Object -First 1)) {
                    [IO.Directory]::Delete($directory.FullName, $false)
                }
            }

            try {
                $running = Get-Process -Id $acadProcess -ErrorAction SilentlyContinue
                if ($running) { $running.WaitForExit() }
                while ($running = Get-Process -Name acad,accoreconsole -ErrorAction SilentlyContinue) {
                    foreach ($instance in $running) { $instance.WaitForExit() }
                }

                $programAutodesk = Join-Path ([Environment]::GetFolderPath('ProgramFiles')) 'Autodesk'
                $install = Join-Path $programAutodesk 'FacadePanels'
                $release = 'HKLM:\SOFTWARE\Autodesk\AutoCAD\R25.0'
                if (Test-Path -LiteralPath $release) {
                    foreach ($product in Get-ChildItem -LiteralPath $release | Where-Object PSChildName -Match '^ACAD-8101(?::[0-9A-F]+)?$') {
                        $key = Join-Path $product.PSPath 'Applications\FacadePanels'
                        if (!(Test-Path -LiteralPath $key)) { continue }
                        $loader = (Get-ItemProperty -LiteralPath $key -Name LOADER).LOADER
                        if ($loader -and [IO.Path]::IsPathRooted($loader) -and
                            [IO.Path]::GetFullPath($loader).StartsWith($install + '\', [StringComparison]::OrdinalIgnoreCase) -and
                            [IO.Path]::GetFileName($loader) -eq 'FacadePanels.dll') {
                            Remove-Item -LiteralPath $key -Recurse
                        }
                    }
                }

                if (Get-PlainDirectory $programAutodesk) {
                    $installed = Get-PlainDirectory $install
                    if ($installed) {
                        foreach ($version in Get-ChildItem -LiteralPath $installed.FullName -Directory | Where-Object Name -Match '^\d+\.\d+\.\d+$') {
                            if (!(Get-PlainDirectory $version.FullName)) { continue }
                            $dll = Join-Path $version.FullName 'FacadePanels.dll'
                            if (Test-Path -LiteralPath $dll -PathType Leaf) { Remove-Item -LiteralPath $dll -Force }
                            Remove-EmptyDirectory $version
                        }
                        Remove-EmptyDirectory $installed
                    }
                }

                foreach ($base in @($programAutodesk, (Join-Path $env:ProgramData 'Autodesk'), (Join-Path $roaming 'Autodesk'))) {
                    if (!(Get-PlainDirectory $base)) { continue }
                    $bundles = Get-PlainDirectory (Join-Path $base 'ApplicationPlugins')
                    if (!$bundles) { continue }
                    foreach ($candidate in Get-ChildItem -LiteralPath $bundles.FullName -Directory | Where-Object Name -Match '^FacadePanels(?:\.bundle|\.disabled-[a-f0-9]{32})$') {
                        $bundle = Get-PlainDirectory $candidate.FullName
                        $manifest = Join-Path $bundle.FullName 'PackageContents.xml'
                        if (!(Test-Path -LiteralPath $manifest -PathType Leaf)) { continue }
                        [xml]$package = Get-Content -LiteralPath $manifest -Raw
                        if ($package.ApplicationPackage.Name -ne 'FacadePanels') { continue }
                        $contents = Get-PlainDirectory (Join-Path $bundle.FullName 'Contents')
                        if ($contents) {
                            $windows = Get-PlainDirectory (Join-Path $contents.FullName 'Windows')
                            if ($windows) {
                                $legacyDll = Join-Path $windows.FullName 'FacadePanels.dll'
                                if (Test-Path -LiteralPath $legacyDll -PathType Leaf) { Remove-Item -LiteralPath $legacyDll -Force }
                                Remove-EmptyDirectory $windows
                            }
                            Remove-EmptyDirectory $contents
                        }
                        Remove-Item -LiteralPath $manifest -Force
                        Remove-EmptyDirectory $bundle
                    }
                }

                $settings = Get-PlainDirectory (Join-Path $local 'MoonCAD')
                if ($settings) {
                    $language = Join-Path $settings.FullName 'language.txt'
                    if (Test-Path -LiteralPath $language -PathType Leaf) { Remove-Item -LiteralPath $language -Force }
                    Remove-EmptyDirectory $settings
                }
                [void][Windows.Forms.MessageBox]::Show('MoonCAD has been removed. / MoonCAD удалён.', 'MoonCAD')
            } catch {
                [void][Windows.Forms.MessageBox]::Show(('MoonCAD removal failed. / Не удалось завершить удаление MoonCAD.' + "`n" + $_.Exception.Message), 'MoonCAD')
                exit 1
            }
            """;
    }
}
#endif
