using System;
using System.Diagnostics;
using System.Windows.Forms;
using Autodesk.AutoCAD.Runtime;
using Acad = Autodesk.AutoCAD.ApplicationServices.Core.Application;

namespace FacadePanels
{
    public partial class Commands
    {
        private const string MoonCadRepository = "https://github.com/myym00n/MoonCAD";

        [CommandMethod("FPGITHUB")]
        public void OpenMoonCadRepository() => OpenMoonCadLink(MoonCadRepository);

        [CommandMethod("FPUPDATES")]
        public void OpenMoonCadUpdates() => OpenMoonCadLink(MoonCadRepository + "/releases/latest");

        private static void OpenMoonCadLink(string address)
        {
            try
            {
                using var process = Process.Start(new ProcessStartInfo(address) { UseShellExecute = true });
            }
            catch (System.Exception ex) when (ex is System.ComponentModel.Win32Exception || ex is InvalidOperationException)
            {
                Acad.DocumentManager.MdiActiveDocument?.Editor.WriteMessage(Ui.Text("\nНе удалось открыть браузер. ", "\nCould not open the browser. ") + address);
            }
        }

        private static Control MoonCadProjectPage()
        {
            var page = new PalettePage();
            page.AddReadout($"MoonCAD {typeof(Commands).Assembly.GetName().Version.ToString(3)}");
            page.Action(Ui.Text("Репозиторий на GitHub", "GitHub repository"), "FPGITHUB", "↗", Ui.Text("Открой описание и руководство на русском и английском.", "Open the overview and instructions in English and Russian."));
            page.Action(Ui.Text("Скачать обновление", "Download update"), "FPUPDATES", "↓", Ui.Text("Открой последнюю версию MoonCAD на GitHub.", "Open the latest MoonCAD release on GitHub."));
            page.AddReadout(Ui.Text("Если MoonCAD оказался полезен, можете купить автору кофе. Ссылки появятся в репозитории.", "If MoonCAD helped you, buy the author a coffee. Support links will be posted in the repository."));
            return page;
        }
    }
}
