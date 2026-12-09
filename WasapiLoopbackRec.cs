// Enregistreur WASAPI loopback (son du PC) -> fichier WAV.
// Utilise par DesktopRender.au3 : compile une seule fois via PowerShell Add-Type.
// Usage : WasapiLoopbackRec.exe <sortie.wav> <fichier_flag> <fichier_stop> [dureeMaxSecondes]
//   - ecrit <fichier_flag> des que la capture a reellement demarre
//   - s'arrete des que <fichier_stop> existe (ou apres dureeMaxSecondes)
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Diagnostics;

namespace DesktopRenderAudio
{
    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    class MMDeviceEnumeratorComObject
    {
    }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int dataFlow, int stateMask, out IntPtr devices);
        [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, int clsCtx, IntPtr activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object activated);
    }

    [ComImport, Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioClient
    {
        [PreserveSig] int Initialize(int shareMode, int streamFlags, long bufferDuration, long periodicity, IntPtr format, IntPtr audioSessionGuid);
        [PreserveSig] int GetBufferSize(out uint bufferFrames);
        [PreserveSig] int GetStreamLatency(out long latency);
        [PreserveSig] int GetCurrentPadding(out uint padding);
        [PreserveSig] int IsFormatSupported(int shareMode, IntPtr format, out IntPtr closestMatch);
        [PreserveSig] int GetMixFormat(out IntPtr format);
        [PreserveSig] int GetDevicePeriod(out long defaultPeriod, out long minPeriod);
        [PreserveSig] int Start();
        [PreserveSig] int Stop();
        [PreserveSig] int Reset();
        [PreserveSig] int SetEventHandle(IntPtr eventHandle);
        [PreserveSig] int GetService(ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object service);
    }

    [ComImport, Guid("C8ADBD64-E71E-48A0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioCaptureClient
    {
        [PreserveSig] int GetBuffer(out IntPtr data, out uint numFrames, out uint flags, out ulong devicePosition, out ulong qpcPosition);
        [PreserveSig] int ReleaseBuffer(uint numFrames);
        [PreserveSig] int GetNextPacketSize(out uint numFrames);
    }

    static class Program
    {
        const int AUDCLNT_STREAMFLAGS_LOOPBACK = 0x00020000;
        const uint AUDCLNT_BUFFERFLAGS_SILENT = 0x2;
        const int REFTIMES_2_SEC = 20000000; // duree du tampon partage, en unites de 100 ns

        static int Main(string[] args)
        {
            if (args.Length < 3)
            {
                Console.Error.WriteLine("usage: WasapiLoopbackRec <sortie.wav> <fichier_flag> <fichier_stop> [dureeMaxSecondes]");
                return 2;
            }
            int maxSeconds = 10800; // ~3 h : garde le WAV sous la limite des 4 Go
            if (args.Length > 3) int.TryParse(args[3], out maxSeconds);
            try
            {
                return Record(args[0], args[1], args[2], maxSeconds);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex);
                return 1;
            }
        }

        static int Record(string wavPath, string flagPath, string stopPath, int maxSeconds)
        {
            var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
            IMMDevice device;
            Check(enumerator.GetDefaultAudioEndpoint(0 /*eRender*/, 0 /*eConsole*/, out device), "GetDefaultAudioEndpoint");

            var iidAudioClient = new Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2");
            object clientObj;
            Check(device.Activate(ref iidAudioClient, 0x17 /*CLSCTX_ALL*/, IntPtr.Zero, out clientObj), "Activate(IAudioClient)");
            var client = (IAudioClient)clientObj;

            IntPtr fmtPtr;
            Check(client.GetMixFormat(out fmtPtr), "GetMixFormat");
            int cbSize = Marshal.ReadInt16(fmtPtr, 16);
            int fmtBytes = 18 + cbSize;
            byte[] fmt = new byte[fmtBytes];
            Marshal.Copy(fmtPtr, fmt, 0, fmtBytes);
            int blockAlign = BitConverter.ToInt16(fmt, 12);
            int avgBytesPerSec = BitConverter.ToInt32(fmt, 8);

            Check(client.Initialize(0 /*shared*/, AUDCLNT_STREAMFLAGS_LOOPBACK, REFTIMES_2_SEC, 0, fmtPtr, IntPtr.Zero), "Initialize");
            Marshal.FreeCoTaskMem(fmtPtr);

            var iidCapture = new Guid("C8ADBD64-E71E-48A0-A4DE-185C395CD317");
            object captureObj;
            Check(client.GetService(ref iidCapture, out captureObj), "GetService(IAudioCaptureClient)");
            var capture = (IAudioCaptureClient)captureObj;

            using (var fs = new FileStream(wavPath, FileMode.Create, FileAccess.ReadWrite, FileShare.Read))
            using (var w = new BinaryWriter(fs))
            {
                w.Write(System.Text.Encoding.ASCII.GetBytes("RIFF"));
                w.Write(0);
                w.Write(System.Text.Encoding.ASCII.GetBytes("WAVE"));
                w.Write(System.Text.Encoding.ASCII.GetBytes("fmt "));
                w.Write(fmtBytes);
                w.Write(fmt);
                w.Write(System.Text.Encoding.ASCII.GetBytes("data"));
                w.Write(0);
                long dataStart = fs.Position;

                Check(client.Start(), "Start");
                try
                {
                    File.WriteAllText(flagPath, DateTime.UtcNow.Ticks.ToString());

                    var elapsed = Stopwatch.StartNew();
                    var sincePatch = Stopwatch.StartNew();
                    long bytesWritten = 0;
                    byte[] silence = new byte[avgBytesPerSec]; // 1 s de zeros

                    while (!File.Exists(stopPath) && elapsed.Elapsed.TotalSeconds < maxSeconds)
                    {
                        uint packet;
                        Check(capture.GetNextPacketSize(out packet), "GetNextPacketSize");
                        if (packet == 0)
                        {
                            // En loopback, aucun paquet n'arrive quand rien n'est joue :
                            // combler avec du silence pour garder la duree = temps reel.
                            long expected = (long)(elapsed.Elapsed.TotalSeconds * avgBytesPerSec);
                            expected -= expected % blockAlign;
                            long behind = expected - bytesWritten;
                            if (behind > avgBytesPerSec / 5)
                            {
                                while (behind > 0)
                                {
                                    int chunk = (int)Math.Min(behind, silence.Length);
                                    w.Write(silence, 0, chunk);
                                    bytesWritten += chunk;
                                    behind -= chunk;
                                }
                            }
                            Thread.Sleep(5);
                        }
                        else
                        {
                            while (packet != 0)
                            {
                                IntPtr data;
                                uint frames, flags;
                                ulong devPos, qpcPos;
                                Check(capture.GetBuffer(out data, out frames, out flags, out devPos, out qpcPos), "GetBuffer");
                                int cb = (int)frames * blockAlign;
                                byte[] buf = new byte[cb];
                                if ((flags & AUDCLNT_BUFFERFLAGS_SILENT) == 0) Marshal.Copy(data, buf, 0, cb);
                                w.Write(buf, 0, cb);
                                bytesWritten += cb;
                                Check(capture.ReleaseBuffer(frames), "ReleaseBuffer");
                                Check(capture.GetNextPacketSize(out packet), "GetNextPacketSize");
                            }
                        }

                        if (sincePatch.ElapsedMilliseconds > 1000)
                        {
                            PatchSizes(fs, w, dataStart);
                            sincePatch.Restart();
                        }
                    }
                }
                finally
                {
                    client.Stop();
                    PatchSizes(fs, w, dataStart);
                }
            }
            return 0;
        }

        // Met a jour les tailles RIFF/data pour que le WAV reste lisible meme apres un arret brutal.
        static void PatchSizes(FileStream fs, BinaryWriter w, long dataStart)
        {
            w.Flush();
            long fileLen = fs.Length;
            long pos = fs.Position;
            fs.Position = 4;
            w.Write((int)(fileLen - 8));
            fs.Position = dataStart - 4;
            w.Write((int)(fileLen - dataStart));
            w.Flush();
            fs.Position = pos;
        }

        static void Check(int hr, string what)
        {
            if (hr < 0) throw new COMException(what + " a echoue", hr);
        }
    }
}
