using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace LogicReinc.BlendFarm.Agent
{
    /// <summary>How long a render is expected to take, and how far off that may be.</summary>
    public class RenderEstimate
    {
        public double Seconds { get; set; }
        /// <summary>The likely range is Seconds * LowFactor to Seconds * HighFactor</summary>
        public double LowFactor { get; set; }
        public double HighFactor { get; set; }
        /// <summary>medium or low</summary>
        public string Confidence { get; set; }
        /// <summary>What the estimate is based on, for the agent to pass on</summary>
        public string Basis { get; set; }
    }

    /// <summary>
    /// Estimates render time for the estimate_render tool. Render time grows roughly with pixels x samples x frames, so
    /// the best guide is how fast earlier renders of the same file went. Without those it falls back to the nodes'
    /// measured speed (pixels per ms), which doesn't know the scene or the samples and is only a rough guide.
    /// </summary>
    public static class RenderEstimator
    {
        /// <summary>How many recent jobs to average</summary>
        public const int HistoryDepth = 5;

        public class PastJob
        {
            public bool SameFile { get; set; }
            public long Pixels { get; set; }
            public int Samples { get; set; }
            public int Frames { get; set; }
            public double Seconds { get; set; }
        }

        public class NodeSpeed
        {
            /// <summary>Measured speed, 0 if unknown</summary>
            public double PixelsPerMs { get; set; }
            /// <summary>Fixed cost per render request (Blender start-up, loading the file), 0 if unknown</summary>
            public double StartupMs { get; set; }
        }

        /// <summary>The estimate for a render, or null when there is nothing to base it on (no nodes, or no data)</summary>
        public static RenderEstimate Estimate(IList<PastJob> history, IList<NodeSpeed> nodes, long pixels, int samples, int frames)
        {
            if (nodes == null || nodes.Count == 0 || pixels <= 0 || frames <= 0)
                return null;
            samples = Math.Max(1, samples);
            double work = pixels * (double)samples * frames;

            List<PastJob> usable = (history ?? new List<PastJob>()).Where(x => x.Seconds > 0 && x.Pixels > 0 && x.Samples > 0 && x.Frames > 0).ToList();
            List<PastJob> same = usable.Where(x => x.SameFile).Reverse().Take(HistoryDepth).ToList();
            List<PastJob> basis = same.Count > 0 ? same : usable.AsEnumerable().Reverse().Take(HistoryDepth).ToList();
            if (basis.Count > 0)
            {
                double rate = basis.Sum(x => x.Pixels * (double)x.Samples * x.Frames) / basis.Sum(x => x.Seconds);
                if (rate > 0)
                {
                    if (same.Count > 0)
                        return new RenderEstimate
                        {
                            Seconds = work / rate,
                            LowFactor = 0.75,
                            HighFactor = 1.4,
                            Confidence = "medium",
                            Basis = $"Scaled from {same.Count} earlier render(s) of this file by pixels x samples x frames. Assumes the same nodes as then; heavy frames in an animation can change it."
                        };
                    return new RenderEstimate
                    {
                        Seconds = work / rate,
                        LowFactor = 0.3,
                        HighFactor = 3,
                        Confidence = "low",
                        Basis = $"Scaled from {basis.Count} earlier render(s) of other files. Scenes differ a lot in how heavy they are, so this can be far off; render a quick draft of this file for a better estimate."
                    };
                }
            }

            List<NodeSpeed> measured = nodes.Where(x => x.PixelsPerMs > 0).ToList();
            if (measured.Count == 0)
                return null;
            double pixelsPerMs = measured.Sum(x => x.PixelsPerMs);
            double startup = measured.Average(x => Math.Max(0, x.StartupMs));
            double ms = frames * (double)pixels / pixelsPerMs + startup;
            return new RenderEstimate
            {
                Seconds = ms / 1000.0,
                LowFactor = 0.3,
                HighFactor = 3,
                Confidence = "low",
                Basis = $"From the speed {measured.Count} node(s) measured on their recent renders (pixels per ms). That speed depends on the scene and samples it was measured with, so this is rough; render a quick draft of this file for a better estimate."
            };
        }

        /// <summary>A duration as people say it: "45 s", "12 min", "1 h 20 min", "2 d 3 h"</summary>
        public static string Readable(double seconds)
        {
            if (double.IsNaN(seconds) || seconds < 0)
                seconds = 0;
            if (Math.Round(seconds) < 60)
                return Math.Max(1, (int)Math.Round(seconds)).ToString(CultureInfo.InvariantCulture) + " s";
            int totalMinutes = (int)Math.Round(seconds / 60);
            if (totalMinutes < 60)
                return totalMinutes.ToString(CultureInfo.InvariantCulture) + " min";
            if (totalMinutes < 24 * 60)
            {
                int hours = totalMinutes / 60, rest = totalMinutes % 60;
                return rest == 0 ? $"{hours} h" : $"{hours} h {rest} min";
            }
            int totalHours = (int)Math.Round(seconds / 3600);
            int days = totalHours / 24, hoursLeft = totalHours % 24;
            return hoursLeft == 0 ? $"{days} d" : $"{days} d {hoursLeft} h";
        }
    }
}
