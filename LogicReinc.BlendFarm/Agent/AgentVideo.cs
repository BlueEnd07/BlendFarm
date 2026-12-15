using LogicReinc.BlendFarm.Client;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace LogicReinc.BlendFarm.Agent
{
    /// <summary>Turns rendered frames into an MP4 with ffmpeg, for the encode_video tool.</summary>
    public static class AgentVideo
    {
        private static readonly string[] FrameExtensions = { ".png", ".jpg", ".jpeg", ".bmp", ".tif", ".tiff", ".exr", ".tga", ".webp", ".jp2", ".dpx", ".hdr" };
        private static readonly Regex Numbered = new Regex(@"^(.*?)(\d+)$", RegexOptions.Compiled);
        private static readonly Regex FfmpegFrame = new Regex(@"frame=\s*(\d+)", RegexOptions.Compiled);

        /// <summary>
        /// The numbered frames in a folder (name + number + image extension), in frame order. When the folder holds
        /// several sequences, the longest one is taken. Stem is the sequence's name without the number, or null.
        /// </summary>
        public static (List<string> Frames, string Stem) FindFrames(string folder)
        {
            var sequences = Directory.EnumerateFiles(folder)
                .Select(path => (Path: path, Extension: Path.GetExtension(path).ToLowerInvariant(), Match: Numbered.Match(Path.GetFileNameWithoutExtension(path))))
                .Where(x => FrameExtensions.Contains(x.Extension) && x.Match.Success && x.Match.Groups[2].Value.Length <= 9)
                .GroupBy(x => (Prefix: x.Match.Groups[1].Value.ToLowerInvariant(), x.Extension))
                .OrderByDescending(g => g.Count())
                .ThenBy(g => g.Key.Prefix, StringComparer.Ordinal)
                .ToList();
            if (sequences.Count == 0)
                return (new List<string>(), null);

            var best = sequences[0];
            List<string> frames = best
                .OrderBy(x => long.Parse(x.Match.Groups[2].Value))
                .ThenBy(x => x.Path, StringComparer.OrdinalIgnoreCase)
                .Select(x => x.Path)
                .ToList();
            string stem = best.First().Match.Groups[1].Value.Trim(' ', '-', '_', '.');
            return (frames, string.IsNullOrWhiteSpace(stem) ? null : AgentTools.SafeFileName(stem));
        }

        /// <summary>The name part of a frame file template ("shot_####.png" -> "shot"), or null if it has none</summary>
        public static string StemFromPattern(string pattern)
        {
            if (string.IsNullOrWhiteSpace(pattern))
                return null;
            string stem = Regex.Replace(Path.GetFileNameWithoutExtension(pattern), "#+", "").Trim(' ', '-', '_', '.');
            if (string.IsNullOrWhiteSpace(stem) || stem.Contains("{") || stem.Contains("}"))
                return null;
            return AgentTools.SafeFileName(stem);
        }

        /// <summary>
        /// Encodes the frames (in the given order) into target at fps. Returns null when it worked, otherwise what went
        /// wrong. Reports progress to an agent that asked for it.
        /// </summary>
        public static async Task<string> Encode(string ffmpeg, IList<string> frames, string target, int fps)
        {
            string manifest = null;
            try
            {
                string folder = Path.GetDirectoryName(target);
                if (!string.IsNullOrEmpty(folder))
                    Directory.CreateDirectory(folder);
                manifest = Path.Combine(Path.GetTempPath(), "blendfarm-agent-" + Guid.NewGuid().ToString("N") + ".txt");
                await File.WriteAllTextAsync(manifest, AnimationEncoding.BuildManifest(frames), new UTF8Encoding(false));

                ProcessStartInfo start = new ProcessStartInfo(ffmpeg) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
                foreach (string argument in AnimationEncoding.BuildArguments(manifest, target, fps))
                    start.ArgumentList.Add(argument);

                McpProgress.Report(0, frames.Count, $"Encoding {frames.Count} frames");
                using (Process process = Process.Start(start))
                {
                    if (process == null)
                        return "ffmpeg didn't start";
                    string line;
                    string last = "";
                    //ffmpeg writes progress with carriage returns; ReadLine splits on those too
                    while ((line = await process.StandardError.ReadLineAsync()) != null)
                    {
                        if (!string.IsNullOrWhiteSpace(line))
                            last = line.Trim();
                        Match match = FfmpegFrame.Match(line);
                        if (match.Success && int.TryParse(match.Groups[1].Value, out int done))
                            McpProgress.Report(Math.Min(done, frames.Count), frames.Count, $"Encoding: frame {done} of {frames.Count}");
                    }
                    await process.WaitForExitAsync();
                    if (process.ExitCode != 0)
                        return $"ffmpeg exited with code {process.ExitCode}: {last}";
                }
                McpProgress.Report(frames.Count, frames.Count, "Encoded");
                return File.Exists(target) ? null : "ffmpeg finished but wrote no file";
            }
            catch (Exception ex)
            {
                return ex.Message;
            }
            finally
            {
                if (manifest != null)
                    try { File.Delete(manifest); } catch (IOException) { }
            }
        }
    }
}
