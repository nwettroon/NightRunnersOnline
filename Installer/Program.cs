using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;

namespace NightRunnersSetup;

static class Log
{
    static string _path;
    static readonly object Gate = new();

    public static string Path_ => _path;

    public static void Start(string target)
    {
        try
        {
            _path = System.IO.Path.Combine(target, "NightRunnersOnline-Install.log");
            System.IO.File.WriteAllText(_path,
                $"[{DateTime.Now:u}] بدء — المجلد: {target}\n" +
                $"النظام: {Environment.OSVersion} | .NET: {Environment.Version} | 64bit: {Environment.Is64BitProcess}\n" +
                $"إصدار الحزمة: {typeof(Log).Assembly.GetName().Version}\n",
                new System.Text.UTF8Encoding(true));
        }
        catch
        {
            _path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "NightRunnersOnline-Install.log");
            try { System.IO.File.WriteAllText(_path, $"[{DateTime.Now:u}] بدء (مجلد مؤقت) — المجلد: {target}\n"); } catch { }
        }
    }

    public static void Step(string message)
    {
        lock (Gate) { try { System.IO.File.AppendAllText(_path ?? "", $"[{DateTime.Now:u}] {message}\n"); } catch { } }
    }

    public static void Fail(Exception e)
    {
        lock (Gate) { try { System.IO.File.AppendAllText(_path ?? "", $"[{DateTime.Now:u}] فشل: {e}\n"); } catch { } }
    }
}

static class Program
{
    const string GameFolderName = "NIGHT-RUNNERS PROLOGUE";

    [STAThread]
    static void Main(string[] args)
    {
        if (args.Length >= 2 && args[0] == "--silent")
        {
            Log.Start(args[1]);
            try
            {
                Extract(args[1]);
                Verify(args[1]);
                Log.Step("تم التثبيت بنجاح");
            }
            catch (Exception e) { Log.Fail(e); }
            return;
        }

        if (args.Length >= 2 && args[0] == "--uninstall")
        {
            Log.Start(args[1]);
            try { RemoveMod(args[1]); Log.Step("تم الحذف"); }
            catch (Exception e) { Log.Fail(e); }
            return;
        }

        ApplicationConfiguration.Initialize();
        string target = FindGame();
        using var form = new Form
        {
            Text = "NIGHT-RUNNERS Online - المثبت",
            Width = 560,
            Height = 290,
            RightToLeft = RightToLeft.Yes,
            RightToLeftLayout = true,
            StartPosition = FormStartPosition.CenterScreen,
            FormBorderStyle = FormBorderStyle.FixedDialog,
            MaximizeBox = false
        };

        var info = new Label
        {
            Left = 16, Top = 16, Width = 510, Height = 60,
            Text = target == null
                ? "ما لقيت اللعبة تلقائيًا. اضغط \"تحديد مجلد اللعبة\" واختر مجلد NIGHT-RUNNERS PROLOGUE."
                : "تم إيجاد اللعبة في:\n" + target
        };
        var pick = new Button { Text = "تحديد مجلد اللعبة", Left = 16, Top = 86, Width = 180, Height = 34 };
        var install = new Button { Text = "تثبيت المود", Left = 210, Top = 86, Width = 160, Height = 34, Enabled = target != null };
        var remove = new Button { Text = "حذف المود", Left = 384, Top = 86, Width = 140, Height = 34, Enabled = target != null };
        var openLog = new Button { Text = "عرض السجل", Left = 16, Top = 132, Width = 140, Height = 28 };
        var status = new Label { Left = 16, Top = 168, Width = 510, Height = 60, Text = "" };

        pick.Click += (_, _) =>
        {
            using var dlg = new FolderBrowserDialog { Description = "اختر مجلد اللعبة (الذي فيه NIGHT-RUNNERS PROLOGUE.exe)" };
            if (dlg.ShowDialog() == DialogResult.OK)
            {
                if (!File.Exists(Path.Combine(dlg.SelectedPath, "NIGHT-RUNNERS PROLOGUE.exe")))
                {
                    status.Text = "هذا المجلد ما فيه اللعبة.";
                    return;
                }
                target = dlg.SelectedPath;
                info.Text = "تم اختيار:\n" + target;
                install.Enabled = true;
                remove.Enabled = true;
            }
        };

        remove.Click += (_, _) =>
        {
            if (MessageBox.Show("حذف المود (BepInEx وملفات ستيم) من مجلد اللعبة؟", "تأكيد",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            Log.Start(target);
            try
            {
                RemoveMod(target);
                Log.Step("تم الحذف");
                status.Text = "تم حذف المود. تقدر تثبّت من جديد نظيف.";
            }
            catch (Exception ex) { Log.Fail(ex); status.Text = "فشل الحذف: " + ex.Message + "  (السجل: " + Log.Path_ + ")"; }
        };

        install.Click += async (_, _) =>
        {
            install.Enabled = false;
            remove.Enabled = false;
            Log.Start(target);
            try
            {
                await Task.Run(() => Extract(target));
                Verify(target);
                Log.Step("تم التثبيت بنجاح");
                status.Text = "تم التثبيت. شغّل اللعبة من ستيم وافتح القائمة بـ Start+Back.";
                MessageBox.Show("تم تثبيت المود بنجاح.\n\nشغّل اللعبة من ستيم، اضغط Start+Back، اختر Host أو Join بالكود.", "تم",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            catch (Exception ex)
            {
                Log.Fail(ex);
                status.Text = "فشل التثبيت: " + ex.Message + "\nالسجل: " + Log.Path_;
            }
            install.Enabled = true;
            remove.Enabled = true;
        };

        openLog.Click += (_, _) =>
        {
            if (string.IsNullOrEmpty(Log.Path_)) { status.Text = "ما فيه سجل بعد. نفّذ تثبيت أو حذف أولًا."; return; }
            try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Log.Path_) { UseShellExecute = true }); }
            catch (Exception ex) { status.Text = "تعذر فتح السجل: " + ex.Message; }
        };

        form.Controls.AddRange(new Control[] { info, pick, install, remove, openLog, status });
        Application.Run(form);
    }

    static void Extract(string target)
    {
        Log.Step("فتح الحزمة");
        using var stream = typeof(Program).Assembly.GetManifestResourceStream("payload.zip")
                           ?? throw new Exception("ملف الحزمة غير موجود");
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read);
        Log.Step("عدد الملفات في الحزمة: " + zip.Entries.Count);
        foreach (var entry in zip.Entries)
        {
            if (string.IsNullOrEmpty(entry.Name)) continue;
            string path = Path.Combine(target, entry.FullName.Replace('/', Path.DirectorySeparatorChar));
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                if (File.Exists(path))
                {
                    try { File.SetAttributes(path, FileAttributes.Normal); } catch { }
                }
                entry.ExtractToFile(path, true);
            }
            catch (Exception e)
            {
                Log.Step("فشل نسخ: " + entry.FullName);
                throw new Exception("تعذر الكتابة في " + entry.FullName + " — " + e.Message, e);
            }
        }
        File.WriteAllText(Path.Combine(target, "steam_appid.txt"), "2707900");
        Log.Step("انتهى فك الحزمة");
    }

    static void Verify(string target)
    {
        string[] needed =
        {
            "winhttp.dll", "steam_api64.dll", "steam_appid.txt", "doorstop_config.ini",
            @"BepInEx\core\BepInEx.Unity.IL2CPP.dll",
            @"BepInEx\plugins\NightRunnersOnline\NightRunnersOnline.dll"
        };
        foreach (string item in needed)
        {
            if (!File.Exists(Path.Combine(target, item)))
                throw new Exception("ملف ناقص بعد التثبيت: " + item);
            Log.Step("موجود: " + item);
        }
    }

    static void RemoveMod(string target)
    {
        if (string.IsNullOrEmpty(target)) return;
        foreach (string dir in new[] { "BepInEx", "dotnet" })
        {
            string path = Path.Combine(target, dir);
            if (Directory.Exists(path))
            {
                try { Directory.Delete(path, true); } catch { }
            }
        }
        foreach (string file in new[] { "winhttp.dll", "doorstop_config.ini", ".doorstop_version", "steam_api64.dll", "steam_appid.txt" })
        {
            string path = Path.Combine(target, file);
            if (!File.Exists(path)) continue;
            try { File.SetAttributes(path, FileAttributes.Normal); } catch { }
            try { File.Delete(path); } catch { }
        }
    }

    static string FindGame()
    {
        try
        {
            var libraries = new List<string>();
            using (var key = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam"))
                if (key?.GetValue("SteamPath") is string p) libraries.Add(p.Replace('/', '\\'));
            libraries.Add(@"C:\Program Files (x86)\Steam");
            libraries.Add(@"D:\steam");
            libraries.Add(@"D:\SteamLibrary");
            libraries.Add(@"E:\SteamLibrary");

            foreach (string lib in libraries)
            {
                string candidate = Path.Combine(lib, "steamapps", "common", GameFolderName);
                if (File.Exists(Path.Combine(candidate, "NIGHT-RUNNERS PROLOGUE.exe"))) return candidate;

                string common = Path.Combine(lib, "steamapps");
                if (!Directory.Exists(common)) continue;
                foreach (string manifest in Directory.GetFiles(common, "appmanifest_*.acf"))
                {
                    string text = File.ReadAllText(manifest);
                    if (!text.Contains(GameFolderName, StringComparison.OrdinalIgnoreCase)) continue;
                    var match = System.Text.RegularExpressions.Regex.Match(text, "\"installdir\"\\s+\"([^\"]+)\"");
                    if (!match.Success) continue;
                    string dir = Path.Combine(common, "common", match.Groups[1].Value);
                    if (File.Exists(Path.Combine(dir, "NIGHT-RUNNERS PROLOGUE.exe"))) return dir;
                }
            }
        }
        catch { }
        return null;
    }
}
