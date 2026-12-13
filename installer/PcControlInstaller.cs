using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Web.Script.Serialization;

namespace PcControlInstaller
{
    internal static class Program
    {
        private const string ResourceName = "pc-control-payload.zip";
        private const string PluginDisplayName = "PC Control";
        private const string PluginVersion = "1.1.0";
        private const string DefaultDirName = "pc-control";

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern uint GetConsoleProcessList(uint[] processList, uint processCount);

        public static int Main(string[] args)
        {
            Console.Title = PluginDisplayName + " v" + PluginVersion + " Installer for Antigravity";

            bool rebuild = false;
            bool uninstall = false;
            bool quiet = false;
            bool showHelp = false;
            string targetDir = null;

            for (int i = 0; i < args.Length; i++)
            {
                string a = (args[i] ?? "").Trim();
                string lower = a.ToLowerInvariant();
                if (lower == "--rebuild" || lower == "-rebuild" || lower == "/rebuild")
                {
                    rebuild = true;
                }
                else if (lower == "--uninstall" || lower == "-uninstall" || lower == "/uninstall")
                {
                    uninstall = true;
                }
                else if (lower == "--quiet" || lower == "-q" || lower == "-quiet" || lower == "--no-pause")
                {
                    quiet = true;
                }
                else if (lower == "--help" || lower == "-h" || lower == "/?" || lower == "-help")
                {
                    showHelp = true;
                }
                else if ((lower == "--target" || lower == "-target") && i + 1 < args.Length)
                {
                    targetDir = args[++i];
                }
                else if (lower.StartsWith("--target=", StringComparison.Ordinal))
                {
                    targetDir = a.Substring("--target=".Length);
                }
                else
                {
                    WriteColor("Unknown argument: " + a, ConsoleColor.Red);
                    PrintHelp();
                    MaybePause(quiet);
                    return 2;
                }
            }

            if (showHelp)
            {
                PrintHelp();
                MaybePause(quiet);
                return 0;
            }

            if (string.IsNullOrWhiteSpace(targetDir))
            {
                string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                targetDir = Path.Combine(userProfile, ".gemini", "config", "plugins", DefaultDirName);
            }
            else
            {
                targetDir = Path.GetFullPath(targetDir);
            }

            int exitCode = 0;
            try
            {
                WriteColor("=== " + PluginDisplayName + " v" + PluginVersion + " Installer for Antigravity ===", ConsoleColor.Cyan);
                Console.WriteLine();

                if (!Environment.Is64BitOperatingSystem)
                {
                    throw new InvalidOperationException("This plugin requires 64-bit Windows (Windows 10/11 x64).");
                }

                if (uninstall)
                {
                    RunUninstall(targetDir);
                }
                else
                {
                    RunInstall(targetDir, rebuild);
                }
            }
            catch (Exception ex)
            {
                exitCode = 1;
                Console.WriteLine();
                WriteColor("ERROR: " + ex.Message, ConsoleColor.Red);
            }

            MaybePause(quiet);
            return exitCode;
        }

        private static void PrintHelp()
        {
            Console.WriteLine(PluginDisplayName + " v" + PluginVersion + " Single-File Installer for Antigravity");
            Console.WriteLine();
            Console.WriteLine("Usage:");
            Console.WriteLine("  pc-control-v" + PluginVersion + "-installer.exe [options]");
            Console.WriteLine();
            Console.WriteLine("Options:");
            Console.WriteLine("  --rebuild        Compile bin\\pc-control-mcp.exe from embedded C# source locally");
            Console.WriteLine("  --uninstall      Remove the installed plugin");
            Console.WriteLine("  --target <dir>   Custom install directory (default: %USERPROFILE%\\.gemini\\config\\plugins\\pc-control)");
            Console.WriteLine("  --quiet, -q      Do not pause for keypress at the end");
            Console.WriteLine("  --help, -h       Show this help message");
        }

        private static void RunUninstall(string targetDir)
        {
            if (!Directory.Exists(targetDir))
            {
                WriteColor("Plugin is not installed at: " + targetDir, ConsoleColor.Yellow);
                return;
            }

            try
            {
                Directory.Delete(targetDir, true);
                WriteColor("Successfully uninstalled " + PluginDisplayName + " from: " + targetDir, ConsoleColor.Green);
            }
            catch (Exception ex)
            {
                WriteColor("Could not remove all files (" + ex.Message + ").", ConsoleColor.Yellow);
                WriteColor("If pc-control-mcp.exe is running in Antigravity, disable 'PC Control' in Customizations first and retry.", ConsoleColor.Yellow);
                throw;
            }
        }

        private static void RunInstall(string targetDir, bool rebuild)
        {
            Console.WriteLine("Installing " + PluginDisplayName + " v" + PluginVersion + " -> " + targetDir);
            Directory.CreateDirectory(targetDir);

            string binDir = Path.Combine(targetDir, "bin");
            string targetExe = Path.Combine(binDir, "pc-control-mcp.exe");
            bool rotatedRunningExe = false;

            Assembly asm = Assembly.GetExecutingAssembly();
            using (Stream resStream = asm.GetManifestResourceStream(ResourceName))
            {
                if (resStream == null)
                {
                    throw new InvalidOperationException("Embedded payload '" + ResourceName + "' is missing from installer.");
                }

                using (ZipArchive archive = new ZipArchive(resStream, ZipArchiveMode.Read))
                {
                    string fullTargetRoot = Path.GetFullPath(targetDir);
                    if (!fullTargetRoot.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal))
                    {
                        fullTargetRoot += Path.DirectorySeparatorChar;
                    }

                    foreach (ZipArchiveEntry entry in archive.Entries)
                    {
                        if (string.IsNullOrEmpty(entry.Name))
                        {
                            continue;
                        }

                        string relPath = entry.FullName.Replace('/', Path.DirectorySeparatorChar);
                        string destPath = Path.GetFullPath(Path.Combine(targetDir, relPath));

                        // Guard against zip-slip path traversal
                        if (!destPath.StartsWith(fullTargetRoot, StringComparison.OrdinalIgnoreCase))
                        {
                            throw new InvalidOperationException("Invalid archive entry path: " + entry.FullName);
                        }

                        bool isServerExe = string.Equals(destPath, Path.GetFullPath(targetExe), StringComparison.OrdinalIgnoreCase);
                        if (isServerExe && rebuild)
                        {
                            // Skip extracting prebuilt exe when user explicitly asked to compile from source
                            continue;
                        }

                        string parent = Path.GetDirectoryName(destPath);
                        if (!string.IsNullOrEmpty(parent))
                        {
                            Directory.CreateDirectory(parent);
                        }

                        if (isServerExe)
                        {
                            CleanupOldBinaries(binDir);
                            if (File.Exists(destPath))
                            {
                                try
                                {
                                    File.Delete(destPath);
                                }
                                catch
                                {
                                    long unixTs = (long)(DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds;
                                    string backupPath = Path.Combine(binDir, "pc-control-mcp.old." + unixTs + ".exe");
                                    File.Move(destPath, backupPath);
                                    rotatedRunningExe = true;
                                    WriteColor("Existing running MCP server rotated to " + Path.GetFileName(backupPath) + ".", ConsoleColor.Yellow);
                                }
                            }
                        }

                        using (Stream entryStream = entry.Open())
                        using (FileStream fs = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None))
                        {
                            entryStream.CopyTo(fs);
                        }
                    }
                }
            }

            if (rebuild)
            {
                WriteColor("Compiling bin\\pc-control-mcp.exe from source (src\\PcControlMcp.cs + src\\OcrEngine.cs + src\\SafetyOverlay.cs)...", ConsoleColor.Cyan);
                RunBuildScript(Path.Combine(targetDir, "build.ps1"));
            }

            if (!File.Exists(targetExe))
            {
                throw new FileNotFoundException("Expected server executable not found after install.", targetExe);
            }

            WriteColor("Verifying installed MCP server (--self-test)...", ConsoleColor.Cyan);
            Dictionary<string, object> selfTest = RunSelfTest(targetExe);

            int monitorCount = 0;
            object monitorsObj;
            if (selfTest.TryGetValue("monitors", out monitorsObj) && monitorsObj is System.Collections.ICollection)
            {
                monitorCount = ((System.Collections.ICollection)monitorsObj).Count;
            }

            string screenDesc = "";
            object vsObj;
            if (selfTest.TryGetValue("virtual_screen", out vsObj) && vsObj is Dictionary<string, object>)
            {
                Dictionary<string, object> vs = (Dictionary<string, object>)vsObj;
                if (vs.ContainsKey("width") && vs.ContainsKey("height"))
                {
                    screenDesc = " (" + vs["width"] + "x" + vs["height"] + " virtual desktop)";
                }
            }

            Console.WriteLine();
            WriteColor("SUCCESS! " + PluginDisplayName + " v" + PluginVersion + " is installed and verified.", ConsoleColor.Green);
            Console.WriteLine("Location: " + targetDir);
            Console.WriteLine("Detected monitors: " + monitorCount + screenDesc);
            Console.WriteLine();
            if (rotatedRunningExe)
            {
                WriteColor("Note: An older server binary was running. Toggle 'PC Control' off/on in Antigravity Customizations (or restart MCP servers) to switch to v" + PluginVersion + ".", ConsoleColor.Yellow);
            }
            else
            {
                WriteColor("Antigravity discovers the plugin automatically (no restart required).", ConsoleColor.Cyan);
                Console.WriteLine("Try asking Antigravity: \"List my open windows and take a screenshot of the active window\"");
            }
        }

        private static void CleanupOldBinaries(string binDir)
        {
            if (!Directory.Exists(binDir))
            {
                return;
            }

            string[] oldFiles = Directory.GetFiles(binDir, "pc-control-mcp.old*.exe");
            for (int i = 0; i < oldFiles.Length; i++)
            {
                try
                {
                    File.Delete(oldFiles[i]);
                }
                catch
                {
                }
            }
        }

        private static void RunBuildScript(string buildScriptPath)
        {
            if (!File.Exists(buildScriptPath))
            {
                throw new FileNotFoundException("Build script not found.", buildScriptPath);
            }

            ProcessStartInfo psi = new ProcessStartInfo();
            psi.FileName = "powershell.exe";
            psi.Arguments = "-NoProfile -ExecutionPolicy Bypass -File \"" + buildScriptPath + "\"";
            psi.UseShellExecute = false;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            psi.CreateNoWindow = true;

            using (Process p = Process.Start(psi))
            {
                string stdout = p.StandardOutput.ReadToEnd();
                string stderr = p.StandardError.ReadToEnd();
                p.WaitForExit();

                if (!string.IsNullOrWhiteSpace(stdout))
                {
                    Console.WriteLine(stdout.Trim());
                }
                if (p.ExitCode != 0)
                {
                    throw new InvalidOperationException("Build failed (exit code " + p.ExitCode + "): " + stderr.Trim());
                }
            }
        }

        private static Dictionary<string, object> RunSelfTest(string exePath)
        {
            ProcessStartInfo psi = new ProcessStartInfo();
            psi.FileName = exePath;
            psi.Arguments = "--self-test";
            psi.UseShellExecute = false;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            psi.CreateNoWindow = true;

            using (Process p = Process.Start(psi))
            {
                string stdout = p.StandardOutput.ReadToEnd();
                string stderr = p.StandardError.ReadToEnd();
                if (!p.WaitForExit(15000))
                {
                    try { p.Kill(); } catch { }
                    throw new InvalidOperationException("Installed binary timed out during --self-test.");
                }
                if (p.ExitCode != 0)
                {
                    throw new InvalidOperationException("Installed binary failed --self-test (exit code " + p.ExitCode + "): " + stderr.Trim());
                }

                JavaScriptSerializer serializer = new JavaScriptSerializer();
                Dictionary<string, object> data = serializer.Deserialize<Dictionary<string, object>>(stdout);
                if (data == null || !data.ContainsKey("is_64bit") || !(data["is_64bit"] is bool) || !(bool)data["is_64bit"])
                {
                    throw new InvalidOperationException("Self-test did not report a valid 64-bit runtime.");
                }
                return data;
            }
        }

        private static bool IsStandaloneConsoleWindow()
        {
            try
            {
                if (Console.IsInputRedirected || Console.IsOutputRedirected)
                {
                    return false;
                }
                uint[] list = new uint[4];
                uint count = GetConsoleProcessList(list, (uint)list.Length);
                return count == 1;
            }
            catch
            {
                return false;
            }
        }

        private static void MaybePause(bool quiet)
        {
            if (!quiet && IsStandaloneConsoleWindow())
            {
                Console.WriteLine();
                Console.Write("Press any key to exit...");
                try
                {
                    Console.ReadKey(true);
                }
                catch
                {
                }
                Console.WriteLine();
            }
        }

        private static void WriteColor(string message, ConsoleColor color)
        {
            ConsoleColor prev = Console.ForegroundColor;
            try
            {
                Console.ForegroundColor = color;
                Console.WriteLine(message);
            }
            finally
            {
                Console.ForegroundColor = prev;
            }
        }
    }
}
