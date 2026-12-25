using System;
using System.Diagnostics;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.Ribbon;
using Autodesk.AutoCAD.Runtime;
using Autodesk.Windows;
using Acad = Autodesk.AutoCAD.ApplicationServices.Core.Application;

[assembly: ExtensionApplication(typeof(FacadePanels.FacadeStartup))]

namespace FacadePanels
{
    public sealed class FacadeStartup : IExtensionApplication
    {
        private bool desktop;

        public void Initialize()
        {
            using var process = Process.GetCurrentProcess();
            desktop = string.Equals(process.ProcessName, "acad", StringComparison.OrdinalIgnoreCase);
            Commands.WatchUnfoldDrawings(true);
            if (desktop) Acad.Idle += InitializeWhenIdle;
        }

        private static void InitializeWhenIdle(object sender, EventArgs args)
        {
            Acad.Idle -= InitializeWhenIdle;
            Commands.StartSurveyRibbon();
        }

        public void Terminate()
        {
            Commands.WatchUnfoldDrawings(false);
            if (!desktop) return;
            Acad.Idle -= InitializeWhenIdle;
            Commands.StopSurveyRibbon();
        }
    }

    public partial class Commands
    {
        private const string RibbonId = "FacadePanels.SurveyRibbon";
        private const string DraftRibbonId = "FacadePanels.DraftingRibbon";
        private static readonly RibbonAction RibbonHandler = new();
        private static RibbonPaletteSet observedRibbon;

        internal static void StartSurveyRibbon()
        {
            Acad.DocumentManager.DocumentActivated += FirstRibbonDocument;
            RibbonServices.RibbonPaletteSetCreated += RestoreSurveyRibbon;
            QueueSurveyRibbon();
        }

        internal static void StopSurveyRibbon()
        {
            Acad.Idle -= UpdateSurveyRibbonWhenIdle;
            Acad.Idle -= ShowSurveyRibbonWhenIdle;
            Acad.DocumentManager.DocumentActivated -= FirstRibbonDocument;
            RibbonServices.RibbonPaletteSetCreated -= RestoreSurveyRibbon;
            if (observedRibbon != null) observedRibbon.WorkspaceLoaded -= RestoreSurveyRibbon;
            observedRibbon = null;
        }

        private static void FirstRibbonDocument(object sender, DocumentCollectionEventArgs args) => QueueSurveyRibbon();

        private static void RestoreSurveyRibbon(object sender, EventArgs args) => QueueSurveyRibbon();

        private static void QueueSurveyRibbon()
        {
            Acad.Idle -= UpdateSurveyRibbonWhenIdle;
            Acad.Idle += UpdateSurveyRibbonWhenIdle;
        }

        private static void UpdateSurveyRibbonWhenIdle(object sender, EventArgs args)
        {
            Acad.Idle -= UpdateSurveyRibbonWhenIdle;
            if (Acad.DocumentManager.MdiActiveDocument == null || !EnsureSurveyRibbon(false)) return;
            Acad.DocumentManager.DocumentActivated -= FirstRibbonDocument;
        }

        [CommandMethod("FPRIBBON")]
        public void ShowSurveyRibbon()
        {
            var doc = Acad.DocumentManager.MdiActiveDocument;
            if (doc == null) return;
            doc.Editor.Command("_.RIBBON");
            if (!EnsureSurveyRibbon(true))
            {
                Acad.Idle -= ShowSurveyRibbonWhenIdle;
                Acad.Idle += ShowSurveyRibbonWhenIdle;
            }
        }

        private static void ShowSurveyRibbonWhenIdle(object sender, EventArgs args)
        {
            Acad.Idle -= ShowSurveyRibbonWhenIdle;
            if (!EnsureSurveyRibbon(true))
                Acad.DocumentManager.MdiActiveDocument?.Editor.WriteMessage(Ui.Text("\nЛента AutoCAD ещё загружается. Повтори FPRIBBON после её открытия.", "\nThe AutoCAD ribbon is still loading. Run FPRIBBON once it opens."));
        }

        private static bool EnsureSurveyRibbon(bool activate)
        {
            var host = RibbonServices.RibbonPaletteSet;
            if (host == null) return false;
            if (!ReferenceEquals(host, observedRibbon))
            {
                if (observedRibbon != null) observedRibbon.WorkspaceLoaded -= RestoreSurveyRibbon;
                observedRibbon = host;
                host.WorkspaceLoaded += RestoreSurveyRibbon;
            }
            var ribbon = host.RibbonControl;
            if (ribbon == null) return false;
            var activeTab = ribbon.ActiveTab;
            var tab = ribbon.FindTab(RibbonId);
            if (tab == null)
            {
                tab = BuildSurveyTab();
                ribbon.Tabs.Add(tab);
            }
            if (ribbon.FindTab(DraftRibbonId) == null)
                ribbon.Tabs.Add(BuildDraftRibbon());
            if (activate)
            {
                tab.IsVisible = true;
                tab.IsActive = true;
            }
            else if (activeTab != null && !ReferenceEquals(activeTab, ribbon.ActiveTab))
                activeTab.IsActive = true;
            return true;
        }

        private sealed record RibbonTool(string Label, string Command, string Help, string Icon,
            RibbonTool[] Menu = null, Color? Accent = null);

        private static RibbonTab BuildSurveyTab()
        {
            const string cloud = "M 3,21 L 7,14 13,16 17,8 23,10 29,18 M 3,24 L 29,24 M 9,27 L 13,27 M 17,27 L 21,27";
            const string view = "M 4,11 L 16,5 28,11 28,22 16,28 4,22 Z M 4,11 L 16,17 28,11 M 16,17 L 16,28";
            const string cut = "M 4,13 L 16,7 28,13 16,19 Z M 4,21 L 16,27 28,21 M 4,17 L 16,23 28,17";
            const string trace = "M 5,25 L 5,9 18,5 27,13 24,25 Z M 3,23 L 7,23 7,27 3,27 Z M 16,3 L 20,3 20,7 16,7 Z";
            const string list = "M 5,5 L 27,5 27,27 5,27 Z M 10,11 L 22,11 M 10,16 L 22,16 M 10,21 L 22,21";
            const string arrow = "M 26,11 L 15,11 Q 8,11 8,20 L 8,25 M 3,16 L 8,10 14,16";
            const string mask = "M 3,11 L 3,4 10,4 M 22,4 L 29,4 29,11 M 29,21 L 29,28 22,28 M 10,28 L 3,28 3,21 M 10,11 L 22,11 22,21 10,21 Z";
            const string top = "M 5,6 L 27,6 27,26 5,26 Z M 13,21 L 13,12 21,12";
            const string orbit = "M 23,6 C 17,2 9,5 6,12 C 2,21 9,27 16,27 C 23,27 27,22 27,17 M 17,9 L 24,8 25,2";
            const string balance = "M 4,8 L 28,8 M 4,16 L 28,16 M 4,24 L 28,24 M 10,4 L 10,12 M 21,12 L 21,20 M 14,20 L 14,28";
            const string frame = "M 5,5 L 27,5 27,27 5,27 Z M 16,5 L 16,27 M 5,17 L 27,17";
            const string dock = "M 4,6 L 28,6 28,26 4,26 Z M 19,6 L 19,26 M 22,11 L 25,11 M 22,16 L 25,16 M 22,21 L 25,21";
            const string wallPicks = "M 4,23 L 11,13 19,10 27,15 M 2,21 L 6,21 6,25 2,25 Z M 9,11 L 13,11 13,15 9,15 Z M 17,8 L 21,8 21,12 17,12 Z M 25,13 L 29,13 29,17 25,17 Z";
            const string room = "M 5,26 L 5,6 26,6 26,17 18,17 18,26 Z M 10,11 L 10,16 M 10,11 L 15,11";
            const string opening = "M 3,23 L 8,23 8,8 24,8 24,23 29,23 M 8,23 L 24,23 M 12,27 L 20,27";
            const string planMenu = "M 5,25 L 5,7 27,7 27,25 Z M 12,7 L 12,17 27,17 M 12,20 L 12,25 M 18,21 L 23,21";
            const string door = "M 6,26 L 6,6 11,6 M 6,26 L 25,26 M 6,6 C 17,6 25,14 25,26";
            const string window = "M 3,11 L 29,11 M 3,21 L 29,21 M 7,7 L 7,25 M 25,7 L 25,25 M 7,16 L 25,16";
            const string stair = "M 4,25 L 4,21 10,21 10,17 16,17 16,13 22,13 22,9 28,9 M 4,27 L 28,27";
            const string arc = "M 4,23 Q 16,1 28,23 M 4,21 L 4,25 M 16,10 L 16,14 M 28,21 L 28,25";
            const string editLines = "M 5,24 L 7,17 21,4 27,10 13,24 Z M 7,17 L 13,24 M 17,8 L 23,14 M 16,27 L 28,27";
            const string spline = "M 3,24 C 10,24 9,7 16,7 C 23,7 21,18 29,18 M 3,22 L 3,26 M 16,5 L 16,9 M 29,16 L 29,20";
            const string centerline = "M 4,7 L 28,7 M 4,25 L 28,25 M 4,16 L 11,16 M 15,16 L 17,16 M 21,16 L 28,16";
            const string offset = "M 5,10 L 26,10 M 5,23 L 26,23 M 16,12 L 16,20 M 12,16 L 16,20 20,16";
            const string join = "M 3,8 L 12,8 16,15 M 16,15 L 21,23 29,23 M 13,12 L 19,12 19,18 13,18 Z";
            const string trim = "M 4,24 L 16,12 M 12,8 L 24,20 M 18,10 L 21,7 M 23,5 L 26,2 M 4,26 L 11,26";
            const string extend = "M 4,24 L 13,24 19,15 M 17,15 L 19,15 20,18 M 22,5 L 22,27 M 24,8 L 28,8";
            var sampleAccent = Color.FromRgb(108, 197, 218);
            var constructAccent = Color.FromRgb(158, 195, 115);
            var editAccent = Color.FromRgb(229, 174, 100);

            var tab = new RibbonTab { Id = RibbonId, Title = "MoonCAD" };
            tab.Panels.Add(MakeRibbonPanel(Ui.Text("Облако", "Cloud"), "Cloud",
                new(Ui.Text("Подключить\nоблако", "Attach\ncloud"), "_.POINTCLOUDATTACH", Ui.Text("Выбери RCP или RCS. Ссылка сохраняется в DWG.", "Select an RCP or RCS point cloud. The reference is stored in the DWG."), cloud),
                new(Ui.Text("Цвета скана", "Scan colors"), "FPSTYLE RGB", Ui.Text("Покажи цвета, записанные в облаке.", "Display the colors recorded in the cloud."), cloud),
                new(Ui.Text("Интенсивность", "Intensity"), "FPSTYLE Intensity", Ui.Text("Покажи интенсивность отражения, если этот канал есть в облаке.", "Display return intensity if the cloud contains that channel."), balance),
                new(Ui.Text("Подрезка", "Crop"), "_.POINTCLOUDCROP", Ui.Text("Ограничь облако по контуру в текущем виде.", "Crop the cloud to an outline in the current view."), mask),
                new(Ui.Text("Копия по оси", "Copy along axis"), "FPCOPYAXIS", Ui.Text("Выбери облако и сторону вставки. Копия сдвинется только по одной оси текущей ПСК.", "Select a cloud and a side. The copy moves along one axis of the current UCS."), view),
                new(Ui.Text("Цвет по высоте", "Elevation colors"), "FPSTYLE Height", Ui.Text("Раскрась облако по координате высоты.", "Color the cloud by elevation."), balance)));
            tab.Panels.Add(MakeRibbonPanel(Ui.Text("Виды", "Views"), "Views",
                new(Ui.Text("Сверху", "Top"), "FPTOP", Ui.Text("Возвращает мировой вид сверху.", "Restore World top view."), top),
                new(Ui.Text("Орбита", "Orbit"), "FPORBIT", Ui.Text("Привяжи центр к точке облака, повтори вращение вокруг этого центра или выбери обычную орбиту.", "Snap the pivot to a cloud point, reuse that pivot, or choose standard orbit."), orbit),
                new(Ui.Text("Одно окно", "Single viewport"), "FPONEVIEW", Ui.Text("Оставь одно видовое окно. Сечения и обрезанные фрагменты сохранятся.", "Keep one viewport. Saved sections and cropped fragments are kept."), top)));
            tab.Panels.Add(MakeRibbonPanel(Ui.Text("Развёртка", "Unfold"), "Unfold",
                new(Ui.Text("По\nконтуру", "From\nfootprint"), "FPUNFOLD", Ui.Text("Нарисуй контур здания сверху или выбери готовый. Задай глубину фасадов.", "Draw or select a building footprint in plan. Set the depth for the façades."), trace),
                new(Ui.Text("Список фасадов", "Façade list"), "FPUNFOLDPANEL", Ui.Text("Управляй фасадами, зонами глубины и временными видами.", "Manage façades, depth zones and auxiliary views."), list),
                new(Ui.Text("Схема фасадов", "Façade map"), "FPUNFOLDMAP", Ui.Text("Открой цветную схему развёртки с номерами фасадов.", "Open the color-coded map of the unfolding with façade numbers."), frame),
                new(Ui.Text("Линии вкл./выкл.", "Toggle guides"), "FPUNFOLDGUIDES", Ui.Text("Переключи видимость рамок, осей и отметок.", "Toggle the visibility of outlines, guide lines and datum lines."), mask),
                new(Ui.Text("Разложить фасад", "Lay out façade"), "FPLAYOUT", Ui.Text("Укажи направление стены и глубину полосы. Виды создаются на общих осях.", "Set the wall direction and band depth. Views are created on shared axes."), view),
                new(Ui.Text("Вдоль стены", "Align to wall"), "FPALIGN", Ui.Text("Задай плоскость фасада двумя точками вдоль стены.", "Set the façade plane using two points along the wall."), trace),
                new(Ui.Text("Обратная сторона", "Reverse view"), "FPFLIP", Ui.Text("Посмотри на плоскость фасада с другой стороны.", "View the façade plane from the opposite side."), arrow),
                new(Ui.Text("Фрагмент", "Fragment"), "FPFOCUS", Ui.Text("Выдели участок фасада, задай место вставки и выбери, открывать ли второе видовое окно.", "Select a façade area, place the fragment and choose whether to open a second viewport."), mask),
                new(Ui.Text("Ручная раскладка", "Manual layout"), null, Ui.Text("Покажи виды вдоль заданной стены и разложи подготовленное облако.", "Show views aligned to the wall and lay out a prepared point cloud."), view, new RibbonTool[]
                {
                    new(Ui.Text("Прямо на фасад", "Façade front view"), "_.PLAN _Current", Ui.Text("Смотри перпендикулярно плоскости XY текущей ПСК.", "Look perpendicular to the current UCS XY plane."), view),
                    new(Ui.Text("Сверху вдоль стены", "Wall-aligned top view"), "FPALIGNEDTOP", Ui.Text("Покажи вид сверху с горизонтальной осью вдоль стены.", "Show a top view with its horizontal axis along the wall."), top),
                    new(Ui.Text("Разложить готовую подрезку", "Lay out cropped cloud"), "FPPROJECT", Ui.Text("Создай проекции вручную подрезанного облака. Требуется вертикальная ПСК фасада.", "Create views of a manually cropped cloud. Requires a vertical façade UCS."), view)
                })));
            tab.Panels.Add(MakeRibbonPanel(Ui.Text("Сечения", "Sections"), "Sections",
                new(Ui.Text("Сечение\nв области", "Section in\narea"), "FPSECTIONAREA", Ui.Text("Обведи рабочую область. Затем выбери сечение по отметке, полосе или линии.", "Outline the working area. Then choose a section by elevation, band or line."), cut),
                new(Ui.Text("Список сечений", "Section list"), "FPSECPANEL", Ui.Text("Открой список сечений и переключай предпросмотр в сохранённых границах.", "Open the section list and toggle previews inside the saved boundaries."), list),
                new(Ui.Text("Срез по высоте", "Elevation slice"), "FPSLICE", Ui.Text("Выбери рабочую область, затем задай отметку центра и толщину горизонтального среза.", "Select the working area, then set the center elevation and thickness of the horizontal slice."), cut),
                new(Ui.Text("По двум линиям", "By two lines"), "FPSECTION", Ui.Text("На фасаде обведи область, задай две границы и сторону взгляда.", "Outline an area on the façade, then set two limits and the viewing side."), cut),
                new(Ui.Text("Вернуть полный вид", "Restore full view"), "FPRESTORE", Ui.Text("Закрой рабочий срез или фрагмент. Начерченные линии сохраняются.", "Close a working slice or fragment. Drawn geometry is kept."), arrow),
                new(Ui.Text("Сечение по линии", "Section by line"), "FPSECTIONLINE", Ui.Text("Обведи область и укажи секущую линию в плане. В сечение попадут точки внутри рамки и заданной полосы.", "Outline the working area and pick a cutting line in plan. The section includes points inside both the outline and the band."), cut),
                new(Ui.Text("Инструменты AutoCAD", "AutoCAD tools"), null, Ui.Text("Секущие плоскости AutoCAD и извлечение линий.", "AutoCAD section planes and line extraction."), cut, new RibbonTool[]
                {
                    new(Ui.Text("Плоскость сечения", "Section plane"), "_.SECTIONPLANE _Type _Plane", Ui.Text("Создай объект секущей плоскости.", "Create a section plane object."), cut),
                    new(Ui.Text("Слой заданной толщины", "Slice with thickness"), "_.SECTIONPLANE _Type _Slice", Ui.Text("Создай секущую полосу и настрой её толщину.", "Create a cutting band and set its thickness."), cut),
                    new(Ui.Text("Извлечь линии сечения", "Extract section lines"), "_.PCEXTRACTSECTION", Ui.Text("Запусти извлечение линий по активному сечению AutoCAD.", "Extract lines from the active AutoCAD section."), trace)
                })));
            tab.Panels.Add(MakeRibbonPanel(Ui.Text("Обводка", "Trace"), "Trace",
                new(Ui.Text("Полилиния", "Polyline"), "_.PLINE", Ui.Text("Проведи полилинию штатной командой AutoCAD.", "Draw a polyline with the standard AutoCAD command."), trace),
                new(Ui.Text("Комната по точкам", "Room from picks"), "FPWALLTRACE", Ui.Text("Укажи две или больше точек на каждой стене по обходу. Enter переходит к следующей стене. «Готово» строит единый замкнутый контур через пересечения граней.", "Pick two or more points per wall in sequence. Enter moves to the next wall. Finish builds a closed outline through the wall intersections."), wallPicks, Accent: sampleAccent),
                new(Ui.Text("Комната", "Room"), "FPROOM", Ui.Text("По две точки на каждой стене по обходу. Один Enter в конце строит замкнутый контур по пересечениям стен.", "Pick two points on each wall in order. Press Enter once to build a closed outline from the wall intersections."), room, Accent: constructAccent),
                new(Ui.Text("Проём", "Opening"), "FPOPENING", Ui.Text("Укажи четыре границы проёма подряд. Enter строит прямоугольник, Отменить удаляет последнюю отметку.", "Pick all four edges of the opening in order. Enter builds the rectangle. Undo removes the last point."), opening, Accent: constructAccent),
                new(Ui.Text("Элементы плана", "Plan elements"), null, Ui.Text("Дорисуй отдельные элементы по обмерам.", "Draw individual elements from the survey."), planMenu, new RibbonTool[]
                {
                    new(Ui.Text("Дверь в плане", "Door in plan"), "FPPLANDOOR", Ui.Text("Укажи петлю, край закрытого полотна и сторону открывания.", "Pick the hinge, closed leaf edge and opening side."), door, Accent: constructAccent),
                    new(Ui.Text("Окно в плане", "Window in plan"), "FPPLANWINDOW", Ui.Text("Укажи ширину по одной грани и положение противоположной грани.", "Pick the width along one side and the position of the opposite side."), window, Accent: constructAccent),
                    new(Ui.Text("Прямой лестничный марш", "Straight stair flight"), "FPPLANSTAIR", Ui.Text("Укажи габарит и число равных проступей.", "Set the extents and number of equal treads."), stair, Accent: constructAccent),
                    new(Ui.Text("Дуга по трём точкам", "Three-point arc"), "_.ARC", Ui.Text("Укажи начало, промежуточную точку и конец дуги.", "Pick the start, an intermediate point and the end of the arc."), arc, Accent: constructAccent)
                }, constructAccent),
                new(Ui.Text("Правка линий", "Edit linework"), null, Ui.Text("Инструменты AutoCAD для продолжения обводки и чистки контуров.", "AutoCAD tools for developing and cleaning outlines."), editLines, new RibbonTool[]
                {
                    new(Ui.Text("Плавная кривая", "Smooth curve"), "_.SPLINE", Ui.Text("Проведи сплайн через точки криволинейного участка.", "Draw a spline through picks on a curved section."), spline, Accent: editAccent),
                    new(Ui.Text("Осевая между гранями", "Centerline between edges"), "_.CENTERLINE", Ui.Text("Выбери две начерченные прямые, чтобы провести ось между ними.", "Select two drawn lines to create a centerline."), centerline, Accent: editAccent),
                    new(Ui.Text("Толщина стены", "Offset for wall thickness"), "_.OFFSET", Ui.Text("Задай отступ и сторону для параллельной грани.", "Set an offset distance and side for the parallel edge."), offset, Accent: editAccent),
                    new(Ui.Text("Соединить контуры", "Join outlines"), "_.JOIN", Ui.Text("Объедини совместимые отрезки, дуги или полилинии.", "Join compatible lines, arcs or polylines."), join, Accent: editAccent),
                    new(Ui.Text("Обрезать линии", "Trim lines"), "_.TRIM", Ui.Text("Подрежь лишние участки начерченных линий.", "Trim excess portions of drawn lines."), trim, Accent: editAccent),
                    new(Ui.Text("Продлить линии", "Extend lines"), "_.EXTEND", Ui.Text("Продли линии до выбранной границы.", "Extend lines to the selected boundary."), extend, Accent: editAccent)
                }, editAccent)));
            tab.Panels.Add(MakeRibbonPanel(Ui.Text("Панель", "Tools"), "Tools",
                new(Ui.Text("Боковая\nпалитра", "Side\npalette"), "FPPALTOGGLE", Ui.Text("Покажи или скрой боковую палитру. Повторное открытие возвращает последнюю выбранную вкладку.", "Toggle the side palette. Reopening returns to the last selected tab."), dock),
                new(Ui.Text("Язык / Language", "Language / Язык"), "FPLANGUAGE", Ui.Text("Выбери русский или английский для MoonCAD. Настройка вступит в силу после перезапуска AutoCAD.", "Choose English or Russian for MoonCAD. The setting takes effect after restarting AutoCAD."), balance),
                new(Ui.Text("О MoonCAD", "About MoonCAD"), null, Ui.Text("Репозиторий и обновления MoonCAD.", "MoonCAD repository and updates."), list, new RibbonTool[]
                {
                    new("GitHub", "FPGITHUB", Ui.Text("Открой репозиторий MoonCAD в браузере.", "Open the MoonCAD repository in your browser."), orbit),
                    new(Ui.Text("Обновления", "Updates"), "FPUPDATES", Ui.Text("Открой последнюю версию MoonCAD на GitHub.", "Open the latest MoonCAD release on GitHub."), arrow),
#if !NETFRAMEWORK
                    new(Ui.Text("Удалить MoonCAD", "Uninstall MoonCAD"), "FPUNINSTALL", Ui.Text("Удали установленный MoonCAD и его автозагрузку после закрытия AutoCAD. Чертежи и облака сохранятся.", "Remove the installed MoonCAD and its autoload entries after AutoCAD exits. Drawings and point clouds are kept."), trim, Accent: editAccent)
#endif
                })));
            return tab;
        }

        private static RibbonTab BuildDraftRibbon()
        {
            const string measure = "M 3,21 L 29,21 M 8,14 L 8,25 M 24,14 L 24,25 M 5,24 L 11,18 M 21,24 L 27,18";
            const string level = "M 7,7 L 7,24 M 3,20 L 7,24 11,20 M 7,7 L 28,7 M 14,12 L 26,12";
            const string datum = "M 3,23 L 29,23 M 8,20 L 8,26 M 15,13 C 15,6 23,6 23,13 C 23,20 15,20 15,13 Z M 5,14 L 9,18 13,14";
            const string paper = "M 6,3 L 26,3 26,29 6,29 Z M 10,7 L 22,7 22,22 10,22 Z M 14,25 L 22,25";
            const string scale = "M 5,23 L 5,9 27,9 27,23 Z M 10,9 L 10,15 M 16,9 L 16,13 M 22,9 L 22,15";
            const string addView = "M 4,4 L 20,4 20,27 4,27 Z M 8,9 L 16,9 16,18 8,18 Z M 21,16 L 29,16 M 25,12 L 25,20";
            const string pageSetup = "M 6,3 L 26,3 26,29 6,29 Z M 10,10 L 22,10 M 14,7 L 14,13 M 10,18 L 22,18 M 19,15 L 19,21 M 10,24 L 22,24";
            const string plot = "M 9,11 L 9,3 23,3 23,11 M 8,23 L 4,23 4,11 28,11 28,23 24,23 M 8,20 L 24,20 24,29 8,29 Z M 22,15 L 24,15";
            var measureAccent = Color.FromRgb(241, 181, 90);
            var sheetAccent = Color.FromRgb(126, 201, 188);
            var printAccent = Color.FromRgb(179, 157, 229);

            var tab = new RibbonTab { Id = DraftRibbonId, Title = Ui.Text("MoonCAD Оформление", "MoonCAD Drafting") };
            tab.Panels.Add(MakeRibbonPanel(Ui.Text("Размеры и отметки", "Dimensions and levels"), "DraftDimensions",
                new(Ui.Text("Размеры\nСПДС", "SPDS\ndimensions"), "FPSPDSDIM",
                    Ui.Text("Укажи точки горизонтальной или вертикальной цепочки либо две точки наклонного размера. Числа будут в миллиметрах, оформление с засечками.", "Pick a horizontal or vertical chain or two points for an aligned dimension. Values are in millimeters, with oblique ticks."), measure, Accent: measureAccent),
                new(Ui.Text("Нулевая отметка", "Zero datum"), "FPSPDSZERO",
                    Ui.Text("Поставь отметку 0,000. В режиме «Уровень» пересчитаются связанные отметки. «Полка» переносит подпись.", "Place the zero datum. Level recalculates the linked marks. Label moves the annotation."), datum, Accent: measureAccent),
                new(Ui.Text("Отметки фасада", "Elevation marks"), "FPSPDSLEVEL",
                    Ui.Text("Поставь отметки от сохранённого уровня 0,000 по точкам фасада.", "Pick points on the elevation to create marks relative to the saved zero datum."), level, Accent: measureAccent),
                new(Ui.Text("Масштаб оформления", "Drafting scale"), "FPDRAFTSCALE",
                    Ui.Text("Укажи единицы модели и масштаб листа. Геометрия модели сохраняет реальные размеры.", "Set the model units and sheet scale. Model geometry stays full size."), scale, Accent: measureAccent)));
            tab.Panels.Add(MakeRibbonPanel(Ui.Text("Листы и печать", "Sheets and plotting"), "DraftSheets",
                new(Ui.Text("Новый лист\nиз модели", "New layout\nfrom model"), "FPSPDSSHEET",
                    Ui.Text("Обведи участок модели и выбери формат А4–А0. MoonCAD создаст лист с рамкой и зафиксированным масштабом вида.", "Pick an area in model space and an A4–A0 format. MoonCAD creates a framed layout with a locked view scale."), paper, Accent: sheetAccent),
                new(Ui.Text("Добавить вид на лист", "Add view to layout"), "FPSPDSVIEW",
                    Ui.Text("Выбери участок модели, имя ранее созданного листа и место вида на нём.", "Pick a model area, an existing MoonCAD layout and a location on the sheet."), addView, Accent: sheetAccent),
                new(Ui.Text("Параметры листа", "Page setup"), "_.PAGESETUP",
                    Ui.Text("Открой настройки формата и устройства печати текущего листа.", "Open the current layout's paper format and plotter settings."), pageSetup, Accent: printAccent),
                new(Ui.Text("Печать / PDF", "Plot / PDF"), "_.PLOT",
                    Ui.Text("Открой окно печати AutoCAD для текущего листа.", "Open the AutoCAD plot dialog for the current layout."), plot, Accent: printAccent)));
            return tab;
        }

        private static RibbonPanel MakeRibbonPanel(string title, string id, RibbonTool primary, params RibbonTool[] tools)
        {
            var source = new RibbonPanelSource { Id = RibbonId + "." + id, Title = title };
            if (id == "Tools" || tools.Length % 3 == 0)
                source.Items.Add(MakeRibbonButton(primary, true));
            else
            {
                primary = primary with { Label = primary.Label.Replace('\n', ' ') };
                var rows = new RibbonTool[tools.Length + 1];
                rows[0] = primary;
                tools.CopyTo(rows, 1);
                tools = rows;
            }
            for (int first = 0; first < tools.Length; first += 3)
            {
                var column = new RibbonRowPanel();
                for (int i = first; i < Math.Min(first + 3, tools.Length); i++)
                {
                    if (i > first) column.Items.Add(new RibbonRowBreak());
                    var tool = tools[i];
                    column.Items.Add(tool.Menu == null ? MakeRibbonButton(tool, false) : MakeRibbonMenu(tool, id));
                }
                source.Items.Add(column);
            }
            return new RibbonPanel { Source = source };
        }

        private static RibbonSplitButton MakeRibbonMenu(RibbonTool tool, string panelId)
        {
            var menu = new RibbonSplitButton
            {
                Id = RibbonId + "." + panelId + ".Menu." + tool.Menu[0].Command,
                Text = tool.Label,
                IsSplit = false,
                IsSynchronizedWithCurrentItem = false,
                ShowImage = true,
                ShowText = true,
                Image = DrawRibbonIcon(tool.Icon, 0.5, tool.Accent),
                ToolTip = new RibbonToolTip { Title = tool.Label, Content = tool.Help }
            };
            foreach (var item in tool.Menu) menu.Items.Add(MakeRibbonButton(item, false));
            return menu;
        }

        private static RibbonButton MakeRibbonButton(RibbonTool tool, bool large)
        {
            return new RibbonButton
            {
                Id = RibbonId + "." + tool.Command,
                Text = tool.Label,
                Size = large ? RibbonItemSize.Large : RibbonItemSize.Standard,
                Orientation = large ? Orientation.Vertical : Orientation.Horizontal,
                ShowImage = true,
                ShowText = true,
                Image = DrawRibbonIcon(tool.Icon, 0.5, tool.Accent),
                LargeImage = DrawRibbonIcon(tool.Icon, 1, tool.Accent),
                ToolTip = new RibbonToolTip
                {
                    Title = tool.Label.Replace('\n', ' '),
                    Content = tool.Help,
                    Command = tool.Command
                },
                CommandParameter = tool.Command,
                CommandHandler = RibbonHandler
            };
        }

        private static DrawingImage DrawRibbonIcon(string icon, double scale, Color? accent)
        {
            var drawing = new DrawingGroup { Transform = new ScaleTransform(scale, scale) };
            using (var context = drawing.Open())
            {
                context.DrawRectangle(Brushes.Transparent, null, new System.Windows.Rect(0, 0, 32, 32));
                var outline = new Pen(new SolidColorBrush(accent ?? Color.FromRgb(67, 159, 200)), 1.8)
                {
                    StartLineCap = PenLineCap.Round,
                    EndLineCap = PenLineCap.Round,
                    LineJoin = PenLineJoin.Round
                };
                context.DrawGeometry(null, outline, Geometry.Parse(icon));
            }
            var image = new DrawingImage(drawing);
            image.Freeze();
            return image;
        }

        private sealed class RibbonAction : ICommand
        {
            public event EventHandler CanExecuteChanged
            {
                add => CommandManager.RequerySuggested += value;
                remove => CommandManager.RequerySuggested -= value;
            }

            public bool CanExecute(object parameter) => Acad.DocumentManager.MdiActiveDocument != null;

            public void Execute(object parameter)
            {
                var command = parameter is RibbonButton button ? button.CommandParameter as string : parameter as string;
                if (!string.IsNullOrEmpty(command)) PalettePage.Run(command);
            }
        }
    }
}
