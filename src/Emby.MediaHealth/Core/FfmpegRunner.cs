using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.MediaEncoding;

namespace Emby.MediaHealth.Core
{
    public class ProcessResult
    {
        public int ExitCode { get; set; }
        public string StdOut { get; set; }
        public string StdErr { get; set; }
        public bool Success => ExitCode == 0;

        /// <summary>The program never ran: the system refused to start it (StdErr says why).</summary>
        public bool StartFailed { get; set; }

        /// <summary>
        /// Why a process couldn't start, with what can be checked from here. On Linux .NET reports a working folder it
        /// can't enter and a program it can't run with the same "No such file or directory", so both are looked at.
        /// </summary>
        internal static ProcessResult CouldNotStart(string exe, string workingDirectory, Exception ex)
        {
            string Exists(Func<bool> check) { try { return check() ? "found" : "NOT found"; } catch (Exception) { return "can't tell"; } }
            var where = string.IsNullOrEmpty(workingDirectory) ? "" : $" in {workingDirectory} (folder {Exists(() => Directory.Exists(workingDirectory))})";
            return new ProcessResult
            {
                ExitCode = -1,
                StartFailed = true,
                StdErr = $"couldn't start {exe} (program {Exists(() => File.Exists(exe))}){where}: {ex.Message}"
            };
        }
    }

    /// <summary>
    /// What a tool wrote to its error output, held to a size: the first <see cref="HeadChars"/> characters and the last
    /// <see cref="TailChars"/>. ffmpeg lists the file's tracks, chapters and tags first and prints what was measured
    /// (volumedetect's loudest sample, an SSIM score) last, so a file with a long chapter list must not push the
    /// result out; keeping only the start did.
    /// </summary>
    public sealed class ErrorText
    {
        public const int HeadChars = 32000;
        public const int TailChars = 16000;

        /// <summary>Stands where lines were left out; <see cref="Decode.RealErrors"/> knows it is no error.</summary>
        public const string LeftOutMark = "lines left out here by MediaHealth";

        private readonly StringBuilder _head = new StringBuilder();
        private readonly Queue<string> _tail = new Queue<string>();
        private int _tailChars;
        private int _dropped;

        public void Add(string line)
        {
            if (line == null) return;
            lock (_tail)
            {
                if (_tail.Count == 0 && _head.Length < HeadChars) { _head.AppendLine(line); return; }
                _tail.Enqueue(line);
                _tailChars += line.Length + 1;
                while (_tailChars > TailChars && _tail.Count > 1)
                {
                    _tailChars -= _tail.Dequeue().Length + 1;
                    _dropped++;
                }
            }
        }

        public override string ToString()
        {
            lock (_tail)
            {
                var all = new StringBuilder(_head.ToString());
                if (_dropped > 0) all.AppendLine($"[{_dropped} {LeftOutMark}]");
                foreach (var line in _tail) all.AppendLine(line);
                return all.ToString().Trim();
            }
        }
    }

    public class FfmpegRunner
    {
        private readonly Func<string> _ffmpegPath;
        private readonly Func<string> _ffprobePath;
        private readonly Func<IEnumerable<KeyValuePair<string, string>>> _environment;

        // Funcs, not values: the server admin can change the ffmpeg location while Emby is running.
        public FfmpegRunner(Func<string> ffmpegPath, Func<string> ffprobePath, Func<IEnumerable<KeyValuePair<string, string>>> environment = null)
        {
            _ffmpegPath = ffmpegPath;
            _ffprobePath = ffprobePath;
            _environment = environment ?? (() => Enumerable.Empty<KeyValuePair<string, string>>());
        }

        public static FfmpegRunner FromEmby(IFfmpegManager ffmpeg) => new FfmpegRunner(
            () => ffmpeg.FfmpegConfiguration.EncoderPath,
            () => ffmpeg.FfmpegConfiguration.ProbePath,
            () => (ffmpeg.FfmpegConfiguration.EnvironmentVariables ?? Array.Empty<EnvironmentVariableSetting>())
                .Select(v => new KeyValuePair<string, string>(v.VariableName, v.Value)));

        public Task<ProcessResult> RunFfmpeg(IList<string> args, CancellationToken ct, string workingDirectory = null) =>
            Run(_ffmpegPath(), args, ct, workingDirectory);

        /// <summary>
        /// For a long run that may be stopped part-way: every line ffmpeg writes is handed over as it comes (from
        /// other threads), so what it said up to a stop isn't lost.
        /// </summary>
        public Task<ProcessResult> RunFfmpeg(IList<string> args, CancellationToken ct, Action<string> onOut, Action<string> onError) =>
            Run(_ffmpegPath(), args, ct, null, onOut, onError);

        public Task<ProcessResult> RunFfprobe(IList<string> args, CancellationToken ct) => Run(_ffprobePath(), args, ct, null);

        /// <summary>
        /// Runs ffmpeg with its output going to stdout as raw bytes (e.g. "-f s16le pipe:1"), which <paramref name="read"/>
        /// reads to the end. The exit code and error text come back as usual; StdOut stays empty.
        /// </summary>
        public async Task<(ProcessResult Result, T Value)> RunFfmpegBinary<T>(IList<string> args, Func<Stream, T> read, CancellationToken ct)
        {
            var psi = new ProcessStartInfo(_ffmpegPath(), FfmpegArgs.ToCommandLine(args))
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = false,
                StandardErrorEncoding = new UTF8Encoding(false)
            };
            foreach (var variable in _environment()) psi.EnvironmentVariables[variable.Key] = variable.Value;

            var stderr = new ErrorText();
            using (var proc = new Process { StartInfo = psi })
            {
                proc.ErrorDataReceived += (s, e) => { stderr.Add(e.Data); };
                try { proc.Start(); }
                catch (Exception ex) when (ex is System.ComponentModel.Win32Exception || ex is InvalidOperationException)
                {
                    return (ProcessResult.CouldNotStart(psi.FileName, null, ex), default(T));
                }
                try { proc.PriorityClass = ProcessPriorityClass.BelowNormal; } catch (Exception) { }
                proc.BeginErrorReadLine();
                T value;
                using (ct.Register(() => { try { if (!proc.HasExited) proc.Kill(); } catch { } }))
                {
                    value = await Task.Run(() => read(proc.StandardOutput.BaseStream), ct).ConfigureAwait(false);
                    proc.WaitForExit();
                }
                ct.ThrowIfCancellationRequested();
                return (new ProcessResult { ExitCode = proc.ExitCode, StdOut = string.Empty, StdErr = stderr.ToString() }, value);
            }
        }

        private async Task<ProcessResult> Run(string exe, IList<string> args, CancellationToken ct, string workingDirectory, Action<string> onOut = null, Action<string> onError = null)
        {
            var psi = new ProcessStartInfo(exe, FfmpegArgs.ToCommandLine(args))
            {
                WorkingDirectory = workingDirectory ?? string.Empty,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = false,
                // ffmpeg writes UTF-8; without this Windows decodes it with the ANSI code page ("Español" -> "EspaÃ±ol").
                StandardOutputEncoding = new UTF8Encoding(false),
                StandardErrorEncoding = new UTF8Encoding(false)
            };
            foreach (var variable in _environment())
            {
                psi.EnvironmentVariables[variable.Key] = variable.Value;
            }

            var stdout = new StringBuilder();
            var stderr = new ErrorText();

            using (var proc = new Process { StartInfo = psi, EnableRaisingEvents = true })
            {
                var exited = new TaskCompletionSource<bool>();
                proc.OutputDataReceived += (s, e) =>
                {
                    if (e.Data == null) return;
                    // A listener takes the lines itself: hours of progress lines are not kept in memory.
                    if (onOut != null) onOut(e.Data); else stdout.AppendLine(e.Data);
                };
                proc.ErrorDataReceived += (s, e) => { stderr.Add(e.Data); if (e.Data != null) onError?.Invoke(e.Data); };
                proc.Exited += (s, e) => exited.TrySetResult(true);

                // A program or working folder the system can't use: a failure with the reason, not an error that stops the video.
                try { proc.Start(); }
                catch (Exception ex) when (ex is System.ComponentModel.Win32Exception || ex is InvalidOperationException)
                {
                    return ProcessResult.CouldNotStart(exe, workingDirectory, ex);
                }
                // Background work: playback and Emby's own transcoding come first. (On Linux this is a higher nice value.)
                try { proc.PriorityClass = ProcessPriorityClass.BelowNormal; } catch (Exception) { }
                proc.BeginOutputReadLine();
                proc.BeginErrorReadLine();

                using (ct.Register(() => { try { if (!proc.HasExited) proc.Kill(); } catch { } }))
                {
                    await exited.Task.ConfigureAwait(false);
                }
                proc.WaitForExit();
                ct.ThrowIfCancellationRequested();

                return new ProcessResult { ExitCode = proc.ExitCode, StdOut = stdout.ToString(), StdErr = stderr.ToString() };
            }
        }
    }
}
