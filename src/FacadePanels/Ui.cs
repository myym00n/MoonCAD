using System;
using System.Globalization;
using System.IO;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Runtime;
using Acad = Autodesk.AutoCAD.ApplicationServices.Core.Application;

namespace FacadePanels
{
    internal static class Ui
    {
        private static readonly string PreferencesDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MoonCAD");
        private static readonly string LanguageFile = Path.Combine(PreferencesDirectory, "language.txt");

        internal static bool IsRussian { get; } = LoadRussianPreference();

        internal static string Text(string russian, string english) => IsRussian ? russian : english;

        internal static void SaveLanguage(bool russian)
        {
            Directory.CreateDirectory(PreferencesDirectory);
            File.WriteAllText(LanguageFile, russian ? "ru" : "en");
        }

        private static bool LoadRussianPreference()
        {
            try
            {
                if (File.Exists(LanguageFile))
                {
                    switch (File.ReadAllText(LanguageFile).Trim())
                    {
                        case "ru": return true;
                        case "en": return false;
                    }
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            return CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "ru";
        }
    }

    public partial class Commands
    {
        [CommandMethod("FPLANGUAGE")]
        public void SetMoonCadLanguage()
        {
            var editor = Acad.DocumentManager.MdiActiveDocument?.Editor;
            if (editor == null) return;

            var options = new PromptKeywordOptions(Ui.Text(
                "\nЯзык интерфейса MoonCAD: ", "\nMoonCAD interface language: "));
            options.Keywords.Add("English");
            AddRussianKeyword(options.Keywords, "Russian", "Русский");
            var result = editor.GetKeywords(options);
            if (result.Status != PromptStatus.OK) return;

            bool russian = KeywordName(result) == "Russian";
            try
            {
                Ui.SaveLanguage(russian);
                if (russian != Ui.IsRussian)
                {
                    editor.WriteMessage(Ui.Text(
                        "\nЯзык сохранён. Перезапусти AutoCAD, чтобы применить настройку.",
                        "\nLanguage saved. Restart AutoCAD to apply it."));
                    return;
                }
                editor.WriteMessage(Ui.Text(
                    "\nMoonCAD уже использует выбранный язык.",
                    "\nMoonCAD is already using the selected language."));
            }
            catch (IOException)
            {
                ReportLanguageSaveError(editor);
            }
            catch (UnauthorizedAccessException)
            {
                ReportLanguageSaveError(editor);
            }
        }

        private static void ReportLanguageSaveError(Editor editor) => editor.WriteMessage(Ui.Text(
            "\nНе удалось сохранить язык MoonCAD в настройках пользователя.",
            "\nCould not save the MoonCAD language in your user settings."));
    }
}
