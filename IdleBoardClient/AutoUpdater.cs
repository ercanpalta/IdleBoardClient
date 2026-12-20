using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

namespace IdleBoardClient
{
    /// <summary>
    /// GitHub Releases üzerinden yayınlanan yeni sürümleri arka planda indiren
    /// ve kesintisiz şekilde güncelleyip uygulamayı yeniden başlatan yardımcı sınıf.
    /// </summary>
    public static class AutoUpdater
    {
        public static string CurrentVersion
        {
            get
            {
                var ver = Assembly.GetExecutingAssembly().GetName().Version;
                return ver != null ? $"{ver.Major}.{ver.Minor}.{ver.Build}" : "1.0.0";
            }
        }

        private static int _updateInProgress;

        // Güncelleme paketi yalnızca GitHub'ın HTTPS release/arşiv adreslerinden kabul edilir.
        private static bool IsTrustedDownloadUrl(string url)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
                return false;

            string host = uri.Host.ToLowerInvariant();
            string path = uri.AbsolutePath.ToLowerInvariant();
            string repo = OfficialRepo.ToLowerInvariant();
            return (host == "github.com" && path.StartsWith($"/{repo}/releases/download/", StringComparison.Ordinal))
                || (host == "api.github.com" && path.StartsWith($"/repos/{repo}/", StringComparison.Ordinal));
        }

        private const string OfficialRepo = "ercanpalta/IdleBoardClient";

        private static bool IsDirectoryWritable(string dir)
        {
            try
            {
                string probe = Path.Combine(dir, ".write_test_" + Path.GetRandomFileName());
                File.WriteAllText(probe, "");
                File.Delete(probe);
                return true;
            }
            catch
            {
                return false;
            }
        }

        public static async Task<bool> ApplyUpdateAsync(string downloadUrl, string targetVersion)
        {
            if (string.IsNullOrWhiteSpace(downloadUrl))
                return false;

            if (!IsTrustedDownloadUrl(downloadUrl))
            {
                Logger.LogInfo($"[Otomatik Güncelleme] Güvenilmeyen indirme adresi reddedildi: {downloadUrl}");
                return false;
            }

            if (string.Equals(targetVersion?.TrimStart('v', 'V'), CurrentVersion, StringComparison.OrdinalIgnoreCase))
            {
                Logger.LogInfo($"[Otomatik Guncelleme] Hedef surum ({targetVersion}) zaten yuklu, guncelleme atlandi.");
                return false;
            }

            if (!IsDirectoryWritable(AppDomain.CurrentDomain.BaseDirectory))
            {
                Logger.LogInfo("[Otomatik Guncelleme] Uygulama klasorune yazma izni yok; guncelleme atlandi (yonetici olarak yeniden kurulum gerekebilir).");
                return false;
            }

            if (Interlocked.Exchange(ref _updateInProgress, 1) == 1)
            {
                Logger.LogInfo("[Otomatik Güncelleme] Bir güncelleme zaten sürüyor, yeni istek yok sayıldı.");
                return false;
            }

            string? tempDir = null;
            try
            {
                Logger.LogInfo($"[Otomatik Güncelleme] v{targetVersion} sürümü indiriliyor: {downloadUrl}");

                tempDir = Path.Combine(Path.GetTempPath(), "IdleBoardClient_Update_" + Path.GetRandomFileName().Replace(".", ""));
                Directory.CreateDirectory(tempDir);

                string zipPath = Path.Combine(tempDir, "update.zip");

                using (var httpClient = new HttpClient { Timeout = TimeSpan.FromMinutes(5) })
                {
                    httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("IdleBoardClient-Updater");
                    using var response = await httpClient.GetAsync(downloadUrl, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
                    response.EnsureSuccessStatusCode();

                    await using var zipSource = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
                    await using var zipDest = new FileStream(zipPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true);
                    await zipSource.CopyToAsync(zipDest).ConfigureAwait(false);
                }

                long fileSizeKb = new FileInfo(zipPath).Length / 1024;
                Logger.LogInfo($"[Otomatik Güncelleme] Güncelleme paketi başarıyla indirildi ({fileSizeKb} KB). Güncelleyici komutu hazırlanıyor.");

                string currentAppDir = AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\', '/');
                int currentProcessId = Process.GetCurrentProcess().Id;
                string logsDir = Path.Combine(currentAppDir, "logs");
                string logFile = Path.Combine(logsDir, "update.log");
                string backupDir = Path.Combine(tempDir, "backup");
                string exePath = Path.Combine(currentAppDir, "IdleBoardClient.exe");

                // Geçici güncelleme komut dosyası oluştur
                string scriptPath = Path.Combine(tempDir, "apply_update.cmd");
                string extractedPath = Path.Combine(tempDir, "extracted");

                string scriptContent = $@"@echo off
setlocal
chcp 65001 >nul
set ""LOG_DIR={logsDir}""
set ""LOG_FILE={logFile}""
if not exist ""%LOG_DIR%"" mkdir ""%LOG_DIR%"" >nul 2>&1

echo ========================================================>> ""%LOG_FILE%""
echo [%date% %time%] IdleBoard Client v{targetVersion} guncellemesi basladi (eski PID: {currentProcessId})>> ""%LOG_FILE%""

set /a waited=0
:waitloop
tasklist /fi ""PID eq {currentProcessId}"" /nh 2>nul | findstr /c:""{currentProcessId}"" >nul
if errorlevel 1 goto closed
set /a waited+=1
if %waited% geq 60 goto giveup
timeout /t 1 /nobreak >nul
goto waitloop

:giveup
echo [%date% %time%] HATA: Uygulama 60 saniyede kapanmadi, guncelleme iptal edildi.>> ""%LOG_FILE%""
rd /s /q ""{tempDir}"" >nul 2>&1
exit /b 1

:closed
timeout /t 1 /nobreak >nul

echo [%date% %time%] Yeni surum arsivi aciliyor...>> ""%LOG_FILE%""
powershell -NoProfile -NonInteractive -Command ""Expand-Archive -LiteralPath '{zipPath.Replace("'", "''")}' -DestinationPath '{extractedPath.Replace("'", "''")}' -Force"" >> ""%LOG_FILE%"" 2>&1
if errorlevel 1 (
    echo [%date% %time%] HATA: Arsiv acilamadi, mevcut surum yeniden baslatiliyor.>> ""%LOG_FILE%""
    goto restart
)

if not exist ""{Path.Combine(extractedPath, "IdleBoardClient.exe")}"" (
    echo [%date% %time%] HATA: Arsiv icinde IdleBoardClient.exe bulunamadi, guncelleme iptal edildi.>> ""%LOG_FILE%""
    goto restart
)

echo [%date% %time%] Mevcut surum yedekleniyor...>> ""%LOG_FILE%""
mkdir ""{backupDir}"" >nul 2>&1
robocopy ""{currentAppDir}"" ""{backupDir}"" /E /XD cache logs /XF watermark_cached.png *.user.config /NFL /NDL /NJH /NJS >nul 2>&1

echo [%date% %time%] Dosyalar guncelleniyor...>> ""%LOG_FILE%""
robocopy ""{extractedPath}"" ""{currentAppDir}"" /E /R:3 /W:2 /XD cache logs /XF watermark_cached.png *.user.config /NFL /NDL /NJH /NJS >> ""%LOG_FILE%"" 2>&1
if errorlevel 8 (
    echo [%date% %time%] HATA: Dosya kopyalama basarisiz (robocopy kodu %errorlevel%). Yedekten geri yukleniyor...>> ""%LOG_FILE%""
    robocopy ""{backupDir}"" ""{currentAppDir}"" /E /R:3 /W:2 /NFL /NDL /NJH /NJS >> ""%LOG_FILE%"" 2>&1
    echo [%date% %time%] Yedek geri yuklendi.>> ""%LOG_FILE%""
)

:restart
echo [%date% %time%] Uygulama yeniden baslatiliyor...>> ""%LOG_FILE%""
start """" ""{exePath}""

timeout /t 2 /nobreak >nul
rd /s /q ""{tempDir}"" >nul 2>&1
exit /b 0
";

                await File.WriteAllTextAsync(scriptPath, scriptContent).ConfigureAwait(false);

                // Scripti çalıştır ve mevcut uygulamayı kapat
                var startInfo = new ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    Arguments = $"/c \"\"{scriptPath}\"\"",
                    UseShellExecute = true,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                };

                using (Process.Start(startInfo)) { }

                Logger.LogInfo("[Otomatik Güncelleme] Güncelleyici başlatıldı. Mevcut uygulama kapatılıyor.");
                System.Windows.Application.Current.Dispatcher.Invoke(() =>
                {
                    System.Windows.Application.Current.Shutdown();
                });

                return true;
            }
            catch (Exception ex)
            {
                Logger.LogError("[Otomatik Güncelleme] Güncelleme uygulanırken hata oluştu.", ex);
                if (tempDir != null)
                {
                    try { Directory.Delete(tempDir, true); } catch { }
                }
                Interlocked.Exchange(ref _updateInProgress, 0);
                return false;
            }
        }
    }
}
