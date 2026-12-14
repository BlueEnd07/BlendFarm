using LogicReinc.BlendFarm.Shared;
using SkiaSharp;
using System;
using System.IO;
using System.Linq;

namespace LogicReinc.BlendFarm.Objects
{
    public partial class QueueItem
    {
        /// <summary>Where an animation frame is (or will be) saved</summary>
        internal string GetFramePath(int frame)
        {
            int[] frames = GetFrameNumbers();
            int endFrame = frames.Length > 0 ? frames.Last() : Settings.Frame;
            return Path.Combine(SaveTo ?? "", OutputNaming.FormatOutputFileName(FrameFormat, BuildContext(frame, Settings.Frame, endFrame)));
        }

        /// <summary>A copy of the last rendered image scaled to fit maxSize, or null; safe while the render goes on</summary>
        internal SKBitmap CopyLastImage(int maxSize)
        {
            lock (_lastImageLock)
            {
                if (_lastImage == null || _lastImage.Width <= 0 || _lastImage.Height <= 0)
                    return null;
                return Agent.AgentImages.Fit(_lastImage, maxSize, copy: true);
            }
        }
    }
}
