using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.Win32;

namespace ZapretUi
{
    public class ZapretState
    {
        public bool Running;
        public string ProcName; // winws.exe или winws2.exe — по факту запущенного процесса
        public bool ServiceExists;
        public string ServiceStatus;
        public string ServiceStrategy;
        public string DivertStatus;
        public string Mode;   // none | service | manual | unknown
        public string Active;
        public bool Testing;
    }

    // Стратегия: файл .bat и имя без расширения — именно так оно everywhere в UI, истории и результатах
    public class Strategy
    {
        public FileInfo File;
        public string Name; // basename, без .bat
    }

    public class GameFilterInfo
    {
        public string Mode;   // off | all | tcp | udp
        public string TCP;
        public string UDP;
        public string Any;
        public string TcpRange;
        public string UdpRange;
    }

    public static class Zapret
    {
        // ---------- strategies ----------

        public static Strategy[] GetStrategies()
        {
            if (!Directory.Exists(Ctx.Root)) return Array.Empty<Strategy>();
            return Directory.GetFiles(Ctx.Root, "*.bat")
                .Where(f => !Path.GetFileName(f).StartsWith("service", StringComparison.OrdinalIgnoreCase)
                    && !Path.GetFileName(f).StartsWith("~", StringComparison.Ordinal)
                    && !Path.GetFileNameWithoutExtension(f).Equals(Ctx.BaselineName, StringComparison.OrdinalIgnoreCase))
                .Select(f => new Strategy { File = new FileInfo(f), Name = Path.GetFileNameWithoutExtension(f) })
                .OrderBy(s => s.File.Name, Str.NaturalComparer)
                .ToArray();
        }

        public static void NewBaselineBat()
        {
            // winws2 (zapret 2.x) не знает старых --wf-tcp/--wf-udp — фильтруем порт 1 в новом синтаксисе
            string line = Ctx.IsWinws2
                ? "start \"zapret: %~n0\" /min \"%~dp0bin\\winws2.exe\" --wf-tcp-in=1 --wf-udp-in=1 --wf-tcp-out=1 --wf-udp-out=1"
                : "start \"zapret: %~n0\" /min \"%~dp0bin\\winws.exe\" --wf-tcp=1 --wf-udp=1";
            Fs.WriteTextFile(Ctx.BaselineBat, new[]
            {
                "@echo off",
                ":: Created by zapret-ui for the \"no bypass\" test run and removed after it.",
                ":: winws watches only port 1, so traffic goes as without zapret.",
                line,
            });
        }

        public static void RemoveBaselineBat()
        {
            try { if (File.Exists(Ctx.BaselineBat)) File.Delete(Ctx.BaselineBat); } catch { }
        }

        // Аргументы winws из .bat: строка от winws.exe"/winws2.exe" до конца (с продолжениями через ^).
        // В стратегиях 2.x блок запуска разбит на строки с пустыми строками между ними — их пропускаем.
        public static string GetBatArgs(string path)
        {
            var sb = new StringBuilder();
            bool capture = false;
            foreach (var raw in File.ReadAllLines(path))
            {
                string line = raw;
                if (!capture)
                {
                    int i = line.IndexOf("winws2.exe\"", StringComparison.Ordinal);
                    int skip = 11;
                    if (i < 0) { i = line.IndexOf("winws.exe\"", StringComparison.Ordinal); skip = 10; }
                    if (i < 0) continue;
                    capture = true;
                    line = line.Substring(i + skip);
                }
                string t = line.TrimEnd();
                if (t.Length == 0) continue; // пустая строка-продолжение в стратегиях 2.x
                bool cont = t.EndsWith("^", StringComparison.Ordinal);
                if (cont) t = t.Substring(0, t.Length - 1);
                sb.Append(' ').Append(t);
                if (!cont) break;
            }
            // Как cmd: ^x вне кавычек превращается в x
            return Regex.Replace(sb.ToString(), "\\^(.)", "$1");
        }

        public static string FormatArgs(string s) => Regex.Replace(s.Replace("\"", "").ToLowerInvariant(), "\\s+", " ").Trim();

        // Значения переменных игрового фильтра — так же, как их выставляет service.bat load_game_filter
        public static GameFilterInfo GameFilterVars(string mode)
        {
            const string all = "1024-65535";
            switch (mode)
            {
                case "all": return new GameFilterInfo { Mode = mode, TCP = all, UDP = all, Any = all };
                case "tcp": return new GameFilterInfo { Mode = mode, TCP = all, UDP = "12", Any = all };
                case "udp": return new GameFilterInfo { Mode = mode, TCP = "12", UDP = all, Any = all };
                default: return new GameFilterInfo { Mode = "off", TCP = "12", UDP = "12", Any = "12" };
            }
        }

        static string ReplaceIgnoreCase(string input, string pattern, string replacement)
            => Regex.Replace(input, Regex.Escape(pattern), m => replacement.Replace("$", "$$"), RegexOptions.IgnoreCase);

        // Режим YouTube WS из utils\youtube_ws.enabled (service.bat load_youtube_ws).
        // Если файла нет — ws-disorder, как в service.bat
        public static string GetYoutubeWsMode()
        {
            string mode = "ws-disorder";
            try
            {
                string f = Path.Combine(Ctx.UtilsDir, "youtube_ws.enabled");
                if (File.Exists(f))
                {
                    var m = Regex.Match(File.ReadAllText(f), "(?im)^\\s*mode=([a-z][a-z0-9-]*)");
                    if (m.Success) mode = m.Groups[1].Value;
                }
            }
            catch { }
            return mode;
        }

        // Как service.bat save_youtube_ws_settings: mode=<name> в utils\youtube_ws.enabled
        public static void SetYoutubeWsMode(string mode)
        {
            var allowed = new[] { "disabled", "ws-fake", "ws-disorder", "ws-disorder2" };
            if (!allowed.Contains(mode)) throw new Exception($"Неизвестный режим YouTube WS: {mode}.");
            Fs.WriteTextFile(Path.Combine(Ctx.UtilsDir, "youtube_ws.enabled"), new[] { "mode=" + mode });
        }

        // Поддержка YouTube WS появилась в service.bat zapret 2.x
        public static bool TestYoutubeWsSupport()
        {
            try { return File.Exists(Ctx.ServiceBat) && File.ReadAllText(Ctx.ServiceBat).Contains("youtube_ws"); }
            catch { return false; }
        }

        // service.bat load_youtube_ws: режим из utils\youtube_ws.enabled (по умолчанию ws-disorder).
        // Возвращает значения %YoutubeWSOptions% и %YoutubeWSProfile% как их выставляет service.bat 2.x
        public static (string Options, string Profile) GetYoutubeWsVars(string mode = null)
        {
            mode ??= GetYoutubeWsMode();
            if (mode == "disabled") return ("", "");
            string actions = mode switch
            {
                "ws-fake" => "--lua-desync=fake:blob=gz:tcp_seq=-10000:tcp_ack=-66000:ip_id=zero:repeats=5 --lua-desync=multidisorder:pos=1,midsld:ip_id=zero",
                "ws-disorder2" => "--lua-desync=multidisorder:pos=1,sld+2,midsld+2,endhost-3:ip_id=zero",
                _ => "--lua-desync=multidisorder:pos=1,midsld-1:ip_id=zero",
            };
            // Относительные пути резолвятся из bin (служба стартует с --chdir, ручной запуск — с cwd=bin)
            string options = "--wf-tcp-empty=1 --ipcache-hostname=1 --lua-init=@\"..\\lua\\wssize-compensate.lua\" --lua-init=@\"..\\lua\\wssize-retry.lua\"";
            if (mode == "ws-fake") options += " --blob=gz:0x00000000";
            string profile = "--name=GooglevideoWS --filter-tcp=443 --hostlist-domains=googlevideo.com --payload=all"
                + " --in-range=-s1 --lua-desync=wssize_first_retry --lua-desync=wssize_compensate --in-range=x"
                + " --lua-desync=wssize:wsize=1:scale=1 --payload=tls_client_hello " + actions + " --new";
            return (options, profile);
        }

        public static string ExpandBatArgs(string path, GameFilterInfo gameVars, (string Options, string Profile)? ytws = null)
        {
            var s = GetBatArgs(path);
            var yt = ytws ?? GetYoutubeWsVars();
            s = ReplaceIgnoreCase(s, "%BIN%", Ctx.BinDir + "\\");
            s = ReplaceIgnoreCase(s, "%LISTS%", Ctx.ListsDir + "\\");
            s = ReplaceIgnoreCase(s, "%LUA%", Path.Combine(Ctx.Root, "lua") + "\\");
            s = ReplaceIgnoreCase(s, "%GameFilterTCP%", gameVars.TCP);
            s = ReplaceIgnoreCase(s, "%GameFilterUDP%", gameVars.UDP);
            s = ReplaceIgnoreCase(s, "%GameFilter%", gameVars.Any);
            s = ReplaceIgnoreCase(s, "%YoutubeWSOptions%", yt.Options);
            s = ReplaceIgnoreCase(s, "%YoutubeWSProfile%", yt.Profile);
            return s;
        }

        public static string GetStrategyArgs(Strategy s)
        {
            string argLine = ExpandBatArgs(s.File.FullName, GetServiceGameFilter()).Trim();
            var m = Regex.Match(argLine, "%\\w+%");
            if (m.Success) throw new Exception($"В {s.Name} есть переменная {m.Value}, которую окно не знает. Запустите этот .bat вручную или через service.bat.");
            if (string.IsNullOrEmpty(argLine)) throw new Exception($"В {s.Name} не найдена строка запуска {Ctx.WinwsExe}.");
            // Как service.bat 2.x: первым аргументом службы идёт --chdir (рабочий каталог = bin, для относительных путей lua)
            if (Ctx.IsWinws2) argLine = "--chdir " + argLine;
            return argLine;
        }

        // ---------- winws / netsh / user lists ----------

        public static bool TestTcpTimestamps()
        {
            var outp = Proc.Capture("netsh.exe", "interface tcp show global") ?? "";
            return Regex.IsMatch(outp, "(?im)(timestamps|RFC 1323).*enabled");
        }

        public static void EnableTcpTimestamps()
        {
            if (TestTcpTimestamps()) return;
            Proc.RunHidden("netsh.exe", "interface tcp set global timestamps=enabled", null);
        }

        // service.bat load_user_lists: создать пустые пользовательские списки, если их нет
        public static void InitializeUserLists()
        {
            var defaults = new Dictionary<string, string[]>
            {
                ["ipset-exclude-user.txt"] = new[] { Ctx.IpPlaceholder },
                ["list-general-user.txt"] = new[] { "# Never leave this file empty", "domain.example.abc" },
                ["list-exclude-user.txt"] = new[] { "domain.example.abc" },
            };
            foreach (var kv in defaults)
            {
                string path = Path.Combine(Ctx.ListsDir, kv.Key);
                if (!File.Exists(path)) Fs.WriteTextFile(path, kv.Value);
            }
        }

        // ---------- state ----------

        public static string FindStrategyByCommandLine(string cmdLine)
        {
            int i = cmdLine.ToLowerInvariant().IndexOf("winws2.exe", StringComparison.Ordinal);
            int skip = 10;
            if (i < 0) { i = cmdLine.ToLowerInvariant().IndexOf("winws.exe", StringComparison.Ordinal); skip = 9; }
            if (i < 0) return null;
            string actual = FormatArgs(cmdLine.Substring(i + skip));
            // Служба 2.x стартует с --chdir первым аргументом — в развёрнутых аргументах .bat его нет
            actual = Regex.Replace(actual, "^--chdir(=\\S+)?\\s+", "");
            // Текущие порты игрового фильтра и стандартные варианты на случай, если фильтр меняли после запуска
            var variants = new List<GameFilterInfo> { GetServiceGameFilter() };
            foreach (var m in new[] { "off", "all", "tcp", "udp" }) variants.Add(GameFilterVars(m));
            // Режим YouTube WS могли переключить после запуска — перебираем все
            var ytVariants = new List<(string, string)> { GetYoutubeWsVars() };
            foreach (var m in new[] { "disabled", "ws-fake", "ws-disorder", "ws-disorder2" }) ytVariants.Add(GetYoutubeWsVars(m));
            foreach (var s in Ctx.Strategies)
                foreach (var v in variants)
                    foreach (var yt in ytVariants)
                        if (FormatArgs(ExpandBatArgs(s.File.FullName, v, yt)) == actual)
                            return s.Name;
            return null;
        }

        // Процессы обхода: winws (1.x) и/или winws2 (2.x)
        public static System.Diagnostics.Process[] GetWinwsProcesses()
        {
            var a = System.Diagnostics.Process.GetProcessesByName("winws");
            var b = System.Diagnostics.Process.GetProcessesByName("winws2");
            if (a.Length == 0) return b;
            if (b.Length == 0) return a;
            var both = new System.Diagnostics.Process[a.Length + b.Length];
            a.CopyTo(both, 0); b.CopyTo(both, a.Length);
            return both;
        }

        public static void KillWinws()
        {
            Proc.KillByName("winws");
            Proc.KillByName("winws2");
        }

        public static ZapretState GetState()
        {
            var procs = GetWinwsProcesses();
            bool svcExists = ServiceInstalled();
            string svcStatus = svcExists ? Proc.ServiceStatus("zapret") : null;
            string divStatus = Proc.ServiceStatus("WinDivert");
            string svcStrategy = null;
            if (svcExists)
            {
                try
                {
                    using var k = Registry.LocalMachine.OpenSubKey(Ctx.SvcKey);
                    svcStrategy = k?.GetValue("zapret-discord-youtube") as string;
                }
                catch { }
            }

            string pids = string.Join(",", procs.Select(p => p.Id).OrderBy(x => x));
            if (pids != Ctx.LastPids)
            {
                Ctx.LastPids = pids;
                Ctx.LastDetected = null;
                foreach (var p in procs)
                {
                    var m = Regex.Match(p.MainWindowTitle ?? "", "^zapret: (.+)$");
                    if (m.Success) { Ctx.LastDetected = m.Groups[1].Value; break; }
                }
                if (Ctx.LastDetected == null && procs.Length > 0)
                {
                    foreach (var p in procs)
                    {
                        string cmd = Proc.GetCommandLine(p.Id);
                        if (!string.IsNullOrEmpty(cmd))
                        {
                            string name = FindStrategyByCommandLine(cmd);
                            if (name != null) { Ctx.LastDetected = name; break; }
                        }
                    }
                }
            }

            // Тест перебирает все стратегии подряд: пока он идёт, историю не пишем
            bool testing = false;
            foreach (var name in new[] { "powershell", "pwsh" })
                foreach (var p in Process.GetProcessesByName(name))
                {
                    string cmd = Proc.GetCommandLine(p.Id);
                    if (!string.IsNullOrEmpty(cmd) && cmd.Contains("test zapret.ps1")) { testing = true; break; }
                }

            string mode = "none"; string active = null;
            if (svcExists && svcStatus == "Running") { mode = "service"; active = svcStrategy; }
            else if (procs.Length > 0)
            {
                if (Ctx.LastDetected != null) { mode = "manual"; active = Ctx.LastDetected; }
                else mode = "unknown";
            }

            return new ZapretState
            {
                Running = procs.Length > 0,
                ProcName = procs.Length > 0 ? procs[0].ProcessName + ".exe" : Ctx.WinwsExe,
                ServiceExists = svcExists,
                ServiceStatus = svcStatus,
                ServiceStrategy = svcStrategy,
                DivertStatus = divStatus,
                Mode = mode,
                Active = active,
                Testing = testing,
            };
        }

        // ---------- service ----------

        // Ключ в реестре пропадает только когда служба удалена до конца
        public static bool ServiceInstalled() => Proc.ServiceExists("zapret");

        public static void RemoveServiceForTest()
        {
            string imagePath = null, strategy = null, description = null;
            try
            {
                using var k = Registry.LocalMachine.OpenSubKey(Ctx.SvcKey);
                if (k != null)
                {
                    imagePath = k.GetValue("ImagePath") as string;
                    strategy = k.GetValue("zapret-discord-youtube") as string;
                    description = k.GetValue("Description") as string;
                }
            }
            catch { }
            if (Ctx.UiState.PendingServiceRestore == null)
            {
                Ctx.UiState.PendingServiceRestore = new PendingRestore { ImagePath = imagePath, Strategy = strategy, Description = description };
                Ctx.UiState.Save();
            }
            Ctx.GraceUntil = DateTime.Now.AddSeconds(30);
            RemoveZapretServiceCore();
        }

        // То же, что «Remove Services» в service.bat для службы zapret
        public static void RemoveZapretServiceCore()
        {
            if (Ctx.GraceUntil < DateTime.Now.AddSeconds(8)) Ctx.GraceUntil = DateTime.Now.AddSeconds(8);
            Proc.Sc("stop zapret");
            Proc.Sc("delete zapret");
            KillWinws();
            GC.Collect();
            GC.WaitForPendingFinalizers();
            for (int i = 0; i < 20 && ServiceInstalled(); i++)
            {
                // SCM службу уже забыл (sc query 1060), а ключ реестра осиротел — убираем его сами,
                // иначе ServiceInstalled() по реестру вечно видит «установленную» службу
                if (Proc.ServiceStatus("zapret") == null)
                {
                    try { Registry.LocalMachine.DeleteSubKeyTree(Ctx.SvcKey, false); } catch { }
                    break;
                }
                Thread.Sleep(250);
            }
            if (ServiceInstalled()) throw new Exception("Служба zapret ещё удаляется. Подождите несколько секунд и попробуйте снова.");
        }

        // «Remove Services» в service.bat: служба zapret, winws и драйвер WinDivert
        public static void RemoveAllServicesCore()
        {
            if (ServiceInstalled()) RemoveZapretServiceCore();
            else KillWinws();
            // После остановки winws драйвер WinDivert обычно выгружается и удаляется сам
            Thread.Sleep(300);
            foreach (var n in new[] { "WinDivert", "WinDivert14" })
            {
                if (!Proc.ServiceExists(n)) continue;
                Proc.Sc("stop " + n);
                Proc.Sc("delete " + n);
            }
            Ctx.GraceUntil = DateTime.Now.AddSeconds(3);
        }

        // То же, что «Install Service» в service.bat: служба с аргументами выбранного .bat
        public static void InstallZapretServiceCore(string name)
        {
            var bat = Ctx.Strategies.FirstOrDefault(b => b.Name == name);
            if (bat == null) throw new Exception($"Не найден файл стратегии: {name}.bat");
            string argLine = GetStrategyArgs(bat);

            // Стратегии ссылаются на lists\*-user.txt; в свежей папке их нет, а без них winws сразу завершается
            InitializeUserLists();
            if (ServiceInstalled()) RemoveZapretServiceCore();
            KillWinws();
            string winws = Ctx.WinwsPath;
            // Кавычки внутри аргументов экранируем, как service.bat 2.x: иначе разбор командной строки
            // sc.exe разрывает значения с пробелами (--name="Domain Quic") и CreateService отклоняет строку
            string argEsc = argLine.Replace("\"", "\\\"");
            // Как New-Service: ImagePath = "winws" аргументы
            Proc.Sc($"create zapret binPath= \"\\\"{winws}\\\" {argEsc}\" start= auto DisplayName= \"zapret\"");
            try
            {
                using var k = Registry.LocalMachine.CreateSubKey(Ctx.SvcKey);
                k?.SetValue("zapret-discord-youtube", name);
            }
            catch { }
            Proc.Sc("description zapret \"Zapret DPI bypass software\"");
            EnableTcpTimestamps();
            Proc.Sc("start zapret");
            Ctx.GraceUntil = DateTime.Now.AddSeconds(8);
            Ctx.UiState.SetLastStrategy(name);

            // Служба может стартовать и тут же упасть — проверяем.
            // winws2 под SCM стартует не мгновенно (StartPending), поэтому ждём до 8 секунд
            string status = null;
            for (int i = 0; i < 16; i++)
            {
                Thread.Sleep(500);
                status = Proc.ServiceStatus("zapret");
                if (status == "Running" && GetWinwsProcesses().Length > 0) break;
                if (status == "Stopped" || status == null) break;
            }
            if (status != "Running" || GetWinwsProcesses().Length == 0)
            {
                var missing = Regex.Matches(argLine, "\"([A-Za-z]:\\\\[^\"]+)\"")
                    .Select(m => m.Groups[1].Value).Distinct().Where(p => !File.Exists(p)).ToArray();
                string why = missing.Length > 0
                    ? "Не найдены файлы:\n" + string.Join("\n", missing)
                    : "Проверьте, не мешает ли антивирус или другой обход (диагностика в service.bat).";
                throw new Exception($"Служба zapret установлена со стратегией {name}, но сразу остановилась.\n\n{why}");
            }
        }

        public static void RestoreServiceAfterTestCore()
        {
            var p = Ctx.UiState.PendingServiceRestore;
            if (p == null) return;
            Ctx.GraceUntil = DateTime.Now.AddSeconds(15);
            if (!ServiceInstalled())
            {
                KillWinws();
                string desc = !string.IsNullOrEmpty(p.Description) ? p.Description : "Zapret DPI bypass software";
                // ImagePath содержит кавычки аргументов (--name="Domain Quic") — экранируем для разбора sc.exe
                string imgEsc = p.ImagePath.Replace("\"", "\\\"");
                Proc.Sc($"create zapret binPath= \"{imgEsc}\" start= auto DisplayName= \"zapret\"");
                Proc.Sc($"description zapret \"{desc}\"");
                if (!string.IsNullOrEmpty(p.Strategy))
                {
                    try
                    {
                        using var k = Registry.LocalMachine.CreateSubKey(Ctx.SvcKey);
                        k?.SetValue("zapret-discord-youtube", p.Strategy);
                    }
                    catch { }
                }
                Proc.Sc("start zapret");
            }
            Ctx.UiState.PendingServiceRestore = null;
            Ctx.UiState.Save();
        }

        // Запуск стратегии без службы (через winws напрямую, без консоли)
        public static void StartStrategyManualCore(string name)
        {
            var bat = Ctx.Strategies.FirstOrDefault(b => b.Name == name);
            if (bat == null) throw new Exception($"Не найден файл стратегии: {name}.bat");
            string argLine = GetStrategyArgs(bat);
            KillWinws();
            Thread.Sleep(300);

            InitializeUserLists();
            EnableTcpTimestamps();
            var psi = new ProcessStartInfo(Ctx.WinwsPath, argLine)
            {
                WorkingDirectory = Ctx.BinDir,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            var p = Process.Start(psi);
            Thread.Sleep(700);
            if (p == null || p.HasExited)
                throw new Exception($"{Ctx.WinwsExe} сразу завершился (код {(p?.ExitCode ?? -1)}). Попробуйте запустить {name}.bat вручную, чтобы увидеть ошибку.");
            Ctx.LastPids = "-";
            Ctx.PendingSource = "ui";
            Ctx.GraceUntil = DateTime.Now.AddSeconds(8);
            Ctx.UiState.SetLastStrategy(name);
        }

        // ---------- game filter ----------

        static GameFilterInfo _gfCache;
        static DateTime _gfCacheAt = DateTime.MinValue;

        public static bool TestGameFilterRanges()
        {
            try { return File.Exists(Ctx.ServiceBat) && File.ReadAllText(Ctx.ServiceBat).Contains("GameFilterTCPRange"); }
            catch { return false; }
        }

        // Разбор файла игрового фильтра любой версии: Mode off|all|tcp|udp и диапазоны (если заданы)
        public static (string Mode, string Tcp, string Udp) ReadGameFilterFile(string path)
        {
            var result = (Mode: "off", Tcp: (string)null, Udp: (string)null);
            if (!File.Exists(path)) return result;
            var lines = File.ReadAllLines(path).Select(l => l.Trim()).Where(l => l.Length > 0).ToArray();
            if (lines.Any(l => l.Contains('=')))
            {
                foreach (var l in lines)
                {
                    int idx = l.IndexOf('=');
                    if (idx < 0) continue;
                    string k = l.Substring(0, idx).Trim().ToLowerInvariant();
                    string v = l.Substring(idx + 1).Trim();
                    switch (k)
                    {
                        case "mode":
                            result.Mode = (v == "all" || v == "tcp" || v == "udp") ? v : "off";
                            break;
                        case "tcp": if (v.Length > 0) result.Tcp = v; else result.Mode = "tcp"; break;
                        case "udp": if (v.Length > 0) result.Udp = v; else result.Mode = "udp"; break;
                        case "all": result.Mode = "all"; break;
                    }
                }
            }
            else
            {
                string first = lines.Length > 0 ? lines[0].ToLowerInvariant() : "";
                result.Mode = first == "all" ? "all" : first == "tcp" ? "tcp" : "udp";
            }
            return result;
        }

        // Значения %GameFilter%, %GameFilterTCP%, %GameFilterUDP% — ровно как их выставит service.bat этой версии
        public static GameFilterInfo GetServiceGameFilter()
        {
            if (_gfCache != null && (DateTime.Now - _gfCacheAt).TotalSeconds < 3) return _gfCache;
            var vars = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                string cmdLine = "/d /s /c \"call \"" + Ctx.ServiceBat + "\" load_game_filter >nul 2>&1 & set GameFilter\"";
                var psi = new ProcessStartInfo("cmd.exe", cmdLine)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    WorkingDirectory = Ctx.Root,
                };
                using var p = Process.Start(psi);
                if (p != null)
                {
                    string outp = p.StandardOutput.ReadToEnd();
                    p.WaitForExit(5000);
                    foreach (Match m in Regex.Matches(outp, "(?m)^(GameFilter\\w*)=(.*?)\\r?$"))
                        vars[m.Groups[1].Value] = m.Groups[2].Value;
                }
            }
            catch { }
            GameFilterInfo g;
            if (vars.ContainsKey("GameFilterTCP"))
            {
                string st = vars.TryGetValue("GameFilterStatus", out var s) ? s : null;
                string mode = "off";
                if (st != null)
                {
                    if (Regex.IsMatch(st, "TCP and UDP")) mode = "all";
                    else if (Regex.IsMatch(st, "\\(TCP\\)")) mode = "tcp";
                    else if (Regex.IsMatch(st, "\\(UDP\\)")) mode = "udp";
                }
                g = new GameFilterInfo
                {
                    Mode = mode,
                    TCP = vars["GameFilterTCP"],
                    UDP = vars.TryGetValue("GameFilterUDP", out var u) ? u : null,
                    Any = vars.TryGetValue("GameFilter", out var a) ? a : null,
                    TcpRange = vars.TryGetValue("GameFilterTCPRange", out var tr) ? tr : null,
                    UdpRange = vars.TryGetValue("GameFilterUDPRange", out var ur) ? ur : null,
                };
            }
            else
            {
                // service.bat не ответил — считаем сами по файлу, как старые версии
                var f = ReadGameFilterFile(Ctx.GameFlag);
                g = GameFilterVars(f.Mode);
            }
            _gfCache = g;
            _gfCacheAt = DateTime.Now;
            return g;
        }

        // Проверка портов как в service.bat: «1024-65535», «27015», через запятую, без ведущих нулей
        public static string TestPortRange(string text)
        {
            string v = Regex.Replace(text ?? "", "\\s", "");
            if (v.Length == 0) return null;
            foreach (var item in v.Split(','))
            {
                var m = Regex.Match(item, "^([1-9]\\d{0,4})(?:-([1-9]\\d{0,4}))?$");
                if (!m.Success) return null;
                int a = int.Parse(m.Groups[1].Value);
                int b = m.Groups[2].Success ? int.Parse(m.Groups[2].Value) : a;
                if (a > 65535 || b > 65535 || a > b) return null;
            }
            return v;
        }

        public static void SetGameFilter(string mode, string tcpRange = null, string udpRange = null)
        {
            if (TestGameFilterRanges())
            {
                var cur = ReadGameFilterFile(Ctx.GameFlag);
                string tcp = tcpRange ?? cur.Tcp ?? "1024-65535";
                string udp = udpRange ?? cur.Udp ?? "1024-65535";
                string m = mode == "off" ? "disabled" : mode;
                Fs.WriteTextFile(Ctx.GameFlag, new[] { $"mode={m}", $"tcp={tcp}", $"udp={udp}" });
            }
            else if (mode == "off")
            {
                try { if (File.Exists(Ctx.GameFlag)) File.Delete(Ctx.GameFlag); } catch { }
            }
            else Fs.WriteTextFile(Ctx.GameFlag, new[] { mode });
            _gfCache = null;
        }

        // ---------- ipset ----------

        public static string GetIpsetStatus()
        {
            if (!File.Exists(Ctx.IpsetFile)) return "any";
            string text = File.ReadAllText(Ctx.IpsetFile).Trim('\uFEFF', ' ', '\r', '\n', '\t');
            if (text.Length == 0) return "any";
            if (text.Contains(Ctx.IpPlaceholder)) return "none";
            return "loaded";
        }

        // Та же логика, что у service.bat: при уходе из loaded полный список сохраняется в .backup
        public static void SetIpsetStatus(string target)
        {
            string cur = GetIpsetStatus();
            if (cur == target) return;
            if (target == "loaded")
            {
                if (!File.Exists(Ctx.IpsetBak)) throw new Exception("Нет сохранённого списка IP. Нажмите «Обновить список IPset».");
                try { if (File.Exists(Ctx.IpsetFile)) File.Delete(Ctx.IpsetFile); } catch { }
                File.Move(Ctx.IpsetBak, Ctx.IpsetFile);
                return;
            }
            if (cur == "loaded") File.Move(Ctx.IpsetFile, Ctx.IpsetBak, true);
            if (target == "none") Fs.WriteTextFile(Ctx.IpsetFile, new[] { Ctx.IpPlaceholder });
            else File.WriteAllBytes(Ctx.IpsetFile, Array.Empty<byte>());
        }

        public static void UpdateIpsetListCore()
        {
            ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;
            using var wc = new WebClient();
            string content = wc.DownloadString(Ctx.IpsetUrl);
            if (string.IsNullOrEmpty(content)) throw new Exception("Не удалось скачать список IPset.");
            Fs.WriteTextFile(Ctx.IpsetFile, content);
        }

        // ---------- misc ----------

        public static string GetLocalVersion()
        {
            try
            {
                var m = Regex.Match(File.ReadAllText(Ctx.ServiceBat), "LOCAL_VERSION=([\\d.]+)");
                if (m.Success) return m.Groups[1].Value;
            }
            catch { }
            return "?";
        }

        // Папка zapret, из которой установлена служба (по пути к winws в ImagePath), или null
        public static string GetServiceRoot()
        {
            string img = null;
            try
            {
                using var k = Registry.LocalMachine.OpenSubKey(Ctx.SvcKey);
                img = k?.GetValue("ImagePath") as string;
            }
            catch { return null; }
            if (img == null) return null;
            var m = Regex.Match(img, "^\\s*\"?([^\"]+?\\\\)bin\\\\winws2?\\.exe", RegexOptions.IgnoreCase);
            return m.Success ? m.Groups[1].Value.TrimEnd('\\') : null;
        }

        public static bool TestSameFolder(string a, string b)
        {
            try { return string.Equals(Path.GetFullPath(a).TrimEnd('\\'), Path.GetFullPath(b).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase); }
            catch { return false; }
        }

        public static bool TestZapretFolder(string dir)
            => File.Exists(Path.Combine(dir, "service.bat"))
                && (File.Exists(Path.Combine(dir, "bin", "winws.exe")) || File.Exists(Path.Combine(dir, "bin", "winws2.exe")));

        // Копирует содержимое папки в другую с заменой файлов
        public static void CopyTree(string from, string to)
        {
            Directory.CreateDirectory(to);
            foreach (var f in Directory.GetFiles(from))
                File.Copy(f, Path.Combine(to, Path.GetFileName(f)), true);
            foreach (var sub in Directory.GetDirectories(from))
                CopyTree(sub, Path.Combine(to, Path.GetFileName(sub)));
        }
    }
}
