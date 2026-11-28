using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using RemoteDesk.Host.Net;
using RemoteDesk.Host.Video;

namespace RemoteDesk.Host;

/// <summary>
/// «RemoteDeskHost.exe selftest [ffmpeg.exe]» — проверка без экрана и GPU (используется в CI):
///  1) криптография совпадает с эталоном (те же векторы проверяет Android-клиент);
///  2) ffmpeg → FLV → парсер выдаёт SPS/PPS и кадры, первый кадр ключевой.
/// Результат пишется в selftest.log рядом с exe, код возврата 0 = успех.
/// </summary>
internal static class SelfTest
{
    public static int Run(string[] args)
    {
        var report = new StringBuilder();
        bool ok = true;
        void Check(bool cond, string name)
        {
            report.AppendLine($"{(cond ? "OK  " : "FAIL")} {name}");
            ok &= cond;
        }

        var salt = Enumerable.Range(0, 16).Select(i => (byte)i).ToArray();
        var key = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes("correct horse battery"), salt, 1000, HashAlgorithmName.SHA256, 32);
        Check(Convert.ToHexString(key) == "02169E674D80C0FC7292E8610C8F17BE140DF062AF9AA33EA85EAABECFFDF08D", "PBKDF2");
        var proof = AuthProof.Compute(key, Enumerable.Repeat((byte)0x11, 32).ToArray(), Enumerable.Repeat((byte)0x22, 32).ToArray());
        Check(Convert.ToHexString(proof) == "893AAFE171710245BC8B167A864656575A31D90941046352905E2078C383124C", "AuthProof");
        Check(CertificateManager.FormatFingerprint(Enumerable.Repeat((byte)0xAB, 32).ToArray()) ==
              "ABAB ABAB ABAB ABAB ABAB ABAB ABAB ABAB", "Fingerprint format");
        Check(PortMapper.IsNonPublic(System.Net.IPAddress.Parse("192.168.1.16"))
              && PortMapper.IsNonPublic(System.Net.IPAddress.Parse("100.72.1.2"))
              && !PortMapper.IsNonPublic(System.Net.IPAddress.Parse("203.0.113.7"))
              && !NetworkInfo.IsLocalPeer(System.Net.IPAddress.Parse("100.72.1.2"))
              && NetworkInfo.IsLocalPeer(System.Net.IPAddress.Parse("::ffff:10.0.0.5")), "Address classes");
        var noMap = new InternetStatus(InternetState.Open, "203.0.113.7", 47801, null, null);
        Check(noMap.Endpoint(47800) == "203.0.113.7:47801" && (noMap with { ExternalPort = 47800 }).Endpoint(47800) == "203.0.113.7",
              "Internet endpoint");

        var ffmpeg = args.Length > 1 ? args[1] : Path.Combine(AppContext.BaseDirectory, "ffmpeg.exe");
        try
        {
            var psi = new ProcessStartInfo(ffmpeg)
            {
                UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true,
            };
            foreach (var a in new[]
                     {
                         "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "testsrc2=size=1280x720:rate=30",
                         "-frames:v", "90", "-c:v", "libx264", "-preset", "ultrafast", "-tune", "zerolatency",
                         "-pix_fmt", "yuv420p", "-g", "30", "-bf", "0", "-flush_packets", "1", "-f", "flv", "pipe:1",
                     }) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi)!;
            _ = p.StandardError.ReadToEndAsync();
            H264Config? cfg = null;
            int frames = 0, keys = 0;
            bool firstKey = false;
            try
            {
                new FlvH264Reader(p.StandardOutput.BaseStream).Run(
                    c => cfg = c,
                    (data, key, _) =>
                    {
                        if (frames == 0) firstKey = key;
                        frames++;
                        if (key) keys++;
                        if (data.Length < 5 || data[0] != 0 || data[1] != 0 || data[2] != 0 || data[3] != 1)
                            throw new InvalidDataException("Кадр не в Annex-B");
                    });
            }
            catch (EndOfStreamException) { }
            p.WaitForExit();
            Check(cfg != null && cfg.Sps.Length > 3 && (cfg.Sps[0] & 0x1F) == 7, "SPS получен");
            Check(cfg != null && cfg.Pps.Length > 0 && (cfg.Pps[0] & 0x1F) == 8, "PPS получен");
            Check(frames == 90, $"Кадров: {frames} из 90");
            Check(firstKey, "Первый кадр ключевой");
            Check(keys >= 3, $"Ключевых кадров: {keys}");
        }
        catch (Exception ex)
        {
            Check(false, "ffmpeg: " + ex.Message);
        }

        report.AppendLine(ok ? "SELFTEST PASSED" : "SELFTEST FAILED");
        File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "selftest.log"), report.ToString());
        return ok ? 0 : 1;
    }
}
