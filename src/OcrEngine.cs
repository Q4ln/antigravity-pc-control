using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Threading;
using Windows.Foundation;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage.Streams;

namespace PcControlMcp
{
    internal sealed class OcrWordResult
    {
        public string Text;
        public Rectangle Bounds;
    }

    internal sealed class OcrLineResult
    {
        public string Text;
        public Rectangle Bounds;
        public List<OcrWordResult> Words;

        public OcrLineResult()
        {
            Text = "";
            Bounds = Rectangle.Empty;
            Words = new List<OcrWordResult>();
        }
    }

    internal sealed class OcrPageResult
    {
        public bool Ok;
        public string Error;
        public string Language;
        public string FullText;
        public List<OcrLineResult> Lines;

        public OcrPageResult()
        {
            Ok = false;
            Error = null;
            Language = "";
            FullText = "";
            Lines = new List<OcrLineResult>();
        }
    }

    internal static class NativeOcr
    {
        private const int DefaultOcrTimeoutMs = 30000;
        private const int FallbackMaxImageDimension = 4096;
        private static int _cachedMaxImageDimension = 0;

        public static List<string> GetAvailableLanguages()
        {
            try
            {
                return ExecuteOnMta<List<string>>(
                    delegate
                    {
                        return GetAvailableLanguagesWinRt();
                    },
                    DefaultOcrTimeoutMs);
            }
            catch
            {
                return new List<string>();
            }
        }

        public static OcrPageResult RecognizeBitmap(Bitmap bmp, string languageTag)
        {
            if (bmp == null)
            {
                return CreateError("Bitmap is null.", languageTag);
            }

            int origWidth;
            int origHeight;
            try
            {
                origWidth = bmp.Width;
                origHeight = bmp.Height;
            }
            catch (Exception ex)
            {
                return CreateError("Failed to inspect bitmap: " + ex.Message, languageTag);
            }

            if (origWidth <= 0 || origHeight <= 0)
            {
                return CreateError("Bitmap dimensions must be positive.", languageTag);
            }

            try
            {
                int maxDim = GetMaxImageDimensionSafe();
                Bitmap workingBmp = bmp;
                bool ownsWorkingBmp = false;
                double scaleBackX = 1.0;
                double scaleBackY = 1.0;

                try
                {
                    if (origWidth > maxDim || origHeight > maxDim)
                    {
                        double downScale = Math.Min((double)maxDim / (double)origWidth, (double)maxDim / (double)origHeight);
                        int scaledW = Math.Max(1, Math.Min(maxDim, (int)Math.Floor((double)origWidth * downScale)));
                        int scaledH = Math.Max(1, Math.Min(maxDim, (int)Math.Floor((double)origHeight * downScale)));

                        Bitmap scaledBmp = new Bitmap(scaledW, scaledH, PixelFormat.Format32bppArgb);
                        try
                        {
                            using (Graphics g = Graphics.FromImage(scaledBmp))
                            {
                                g.CompositingMode = CompositingMode.SourceCopy;
                                g.CompositingQuality = CompositingQuality.HighQuality;
                                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                                g.SmoothingMode = SmoothingMode.HighQuality;
                                g.DrawImage(bmp, new Rectangle(0, 0, scaledW, scaledH), 0, 0, origWidth, origHeight, GraphicsUnit.Pixel);
                            }
                        }
                        catch
                        {
                            scaledBmp.Dispose();
                            throw;
                        }

                        workingBmp = scaledBmp;
                        ownsWorkingBmp = true;
                        scaleBackX = (double)origWidth / (double)scaledW;
                        scaleBackY = (double)origHeight / (double)scaledH;
                    }

                    int workWidth = workingBmp.Width;
                    int workHeight = workingBmp.Height;
                    byte[] bgraBytes = ExtractBgraBytes(workingBmp);

                    return ExecuteOnMta<OcrPageResult>(
                        delegate
                        {
                            return RecognizeBgraWinRt(
                                bgraBytes,
                                workWidth,
                                workHeight,
                                origWidth,
                                origHeight,
                                scaleBackX,
                                scaleBackY,
                                languageTag);
                        },
                        DefaultOcrTimeoutMs);
                }
                finally
                {
                    if (ownsWorkingBmp && workingBmp != null)
                    {
                        workingBmp.Dispose();
                    }
                }
            }
            catch (DllNotFoundException ex)
            {
                return CreateError("Windows native OCR (WinRT) runtime library is missing: " + ex.Message, languageTag);
            }
            catch (EntryPointNotFoundException ex)
            {
                return CreateError("Windows native OCR (WinRT) entry point not found: " + ex.Message, languageTag);
            }
            catch (TypeLoadException ex)
            {
                return CreateError("Windows native OCR (WinRT) is unavailable on this system: " + ex.Message, languageTag);
            }
            catch (PlatformNotSupportedException ex)
            {
                return CreateError("Windows native OCR is not supported on this platform: " + ex.Message, languageTag);
            }
            catch (Exception ex)
            {
                return CreateError("Native OCR failed: " + ex.Message, languageTag);
            }
        }

        private static OcrPageResult CreateError(string errorMessage, string languageTag)
        {
            OcrPageResult result = new OcrPageResult();
            result.Ok = false;
            result.Error = string.IsNullOrEmpty(errorMessage) ? "Unknown OCR error." : errorMessage;
            result.Language = languageTag != null ? languageTag.Trim() : "";
            result.FullText = "";
            result.Lines = new List<OcrLineResult>();
            return result;
        }

        private static int GetMaxImageDimensionSafe()
        {
            int cached = Volatile.Read(ref _cachedMaxImageDimension);
            if (cached > 0)
            {
                return cached;
            }

            try
            {
                int resolved = ExecuteOnMta<int>(
                    delegate
                    {
                        return GetMaxImageDimensionWinRt();
                    },
                    DefaultOcrTimeoutMs);

                if (resolved > 0)
                {
                    Volatile.Write(ref _cachedMaxImageDimension, resolved);
                    return resolved;
                }
            }
            catch
            {
            }

            return FallbackMaxImageDimension;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int GetMaxImageDimensionWinRt()
        {
            uint maxDim = OcrEngine.MaxImageDimension;
            if (maxDim == 0 || maxDim > (uint)int.MaxValue)
            {
                return FallbackMaxImageDimension;
            }
            return (int)maxDim;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static List<string> GetAvailableLanguagesWinRt()
        {
            List<string> result = new List<string>();
            IReadOnlyList<Language> languages = OcrEngine.AvailableRecognizerLanguages;
            if (languages == null)
            {
                return result;
            }

            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < languages.Count; i++)
            {
                Language lang = languages[i];
                if (lang == null)
                {
                    continue;
                }

                string tag = lang.LanguageTag;
                if (!string.IsNullOrWhiteSpace(tag) && seen.Add(tag))
                {
                    result.Add(tag);
                }
            }

            return result;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static OcrPageResult RecognizeBgraWinRt(
            byte[] bgraBytes,
            int workWidth,
            int workHeight,
            int origWidth,
            int origHeight,
            double scaleBackX,
            double scaleBackY,
            string languageTag)
        {
            string engineError;
            OcrEngine engine = CreateEngineWinRt(languageTag, out engineError);
            if (engine == null)
            {
                return CreateError(engineError, languageTag);
            }

            string resolvedLanguage = "";
            if (engine.RecognizerLanguage != null && !string.IsNullOrEmpty(engine.RecognizerLanguage.LanguageTag))
            {
                resolvedLanguage = engine.RecognizerLanguage.LanguageTag;
            }
            else if (!string.IsNullOrWhiteSpace(languageTag))
            {
                resolvedLanguage = languageTag.Trim();
            }

            OcrResult ocrResult;
            using (SoftwareBitmap softwareBitmap = CreateSoftwareBitmapWinRt(bgraBytes, workWidth, workHeight))
            {
                IAsyncOperation<OcrResult> recognizeOp = engine.RecognizeAsync(softwareBitmap);
                ocrResult = WaitAsyncOperationWinRt<OcrResult>(recognizeOp, DefaultOcrTimeoutMs);
            }

            if (ocrResult == null)
            {
                return CreateError("Windows OCR returned an empty result object.", resolvedLanguage);
            }

            OcrPageResult page = new OcrPageResult();
            page.Ok = true;
            page.Error = null;
            page.Language = resolvedLanguage;
            page.Lines = new List<OcrLineResult>();

            List<string> lineTexts = new List<string>();
            IReadOnlyList<OcrLine> srcLines = ocrResult.Lines;
            if (srcLines != null)
            {
                for (int i = 0; i < srcLines.Count; i++)
                {
                    OcrLine srcLine = srcLines[i];
                    if (srcLine == null)
                    {
                        continue;
                    }

                    OcrLineResult lineResult = new OcrLineResult();
                    lineResult.Text = srcLine.Text ?? "";
                    lineResult.Words = new List<OcrWordResult>();

                    bool hasWordBounds = false;
                    int minX = int.MaxValue;
                    int minY = int.MaxValue;
                    int maxX = int.MinValue;
                    int maxY = int.MinValue;

                    IReadOnlyList<OcrWord> srcWords = srcLine.Words;
                    if (srcWords != null)
                    {
                        for (int j = 0; j < srcWords.Count; j++)
                        {
                            OcrWord srcWord = srcWords[j];
                            if (srcWord == null)
                            {
                                continue;
                            }

                            Rectangle wordBounds = ScaleAndClampRect(
                                srcWord.BoundingRect,
                                scaleBackX,
                                scaleBackY,
                                origWidth,
                                origHeight);

                            OcrWordResult wordResult = new OcrWordResult();
                            wordResult.Text = srcWord.Text ?? "";
                            wordResult.Bounds = wordBounds;
                            lineResult.Words.Add(wordResult);

                            if (wordBounds.Width > 0 && wordBounds.Height > 0)
                            {
                                hasWordBounds = true;
                                if (wordBounds.Left < minX) minX = wordBounds.Left;
                                if (wordBounds.Top < minY) minY = wordBounds.Top;
                                if (wordBounds.Right > maxX) maxX = wordBounds.Right;
                                if (wordBounds.Bottom > maxY) maxY = wordBounds.Bottom;
                            }
                        }
                    }

                    if (hasWordBounds)
                    {
                        lineResult.Bounds = new Rectangle(minX, minY, maxX - minX, maxY - minY);
                    }
                    else
                    {
                        lineResult.Bounds = Rectangle.Empty;
                    }

                    page.Lines.Add(lineResult);
                    if (lineResult.Text.Length > 0)
                    {
                        lineTexts.Add(lineResult.Text);
                    }
                }
            }

            if (lineTexts.Count > 0)
            {
                page.FullText = string.Join("\n", lineTexts.ToArray());
            }
            else
            {
                page.FullText = ocrResult.Text ?? "";
            }

            return page;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static OcrEngine CreateEngineWinRt(string languageTag, out string error)
        {
            error = null;
            IReadOnlyList<Language> available = OcrEngine.AvailableRecognizerLanguages;

            if (!string.IsNullOrWhiteSpace(languageTag))
            {
                string requested = languageTag.Trim();
                if (!Language.IsWellFormed(requested))
                {
                    error = "Invalid BCP-47 language tag '" + requested + "'. Available OCR languages: " + FormatAvailableLanguages(available) + ".";
                    return null;
                }

                Language exactLang = new Language(requested);
                if (OcrEngine.IsLanguageSupported(exactLang))
                {
                    OcrEngine exactEngine = OcrEngine.TryCreateFromLanguage(exactLang);
                    if (exactEngine != null)
                    {
                        return exactEngine;
                    }
                }

                Language matched = FindMatchingAvailableLanguage(available, requested);
                if (matched != null)
                {
                    OcrEngine matchedEngine = OcrEngine.TryCreateFromLanguage(matched);
                    if (matchedEngine != null)
                    {
                        return matchedEngine;
                    }
                }

                error = "OCR language '" + requested + "' is not installed or supported. Available OCR languages: " + FormatAvailableLanguages(available) + ".";
                return null;
            }

            OcrEngine profileEngine = OcrEngine.TryCreateFromUserProfileLanguages();
            if (profileEngine != null)
            {
                return profileEngine;
            }

            if (available != null)
            {
                for (int i = 0; i < available.Count; i++)
                {
                    Language candidate = available[i];
                    if (candidate == null)
                    {
                        continue;
                    }

                    OcrEngine fallbackEngine = OcrEngine.TryCreateFromLanguage(candidate);
                    if (fallbackEngine != null)
                    {
                        return fallbackEngine;
                    }
                }
            }

            error = "No Windows OCR language packs are installed or available. Install an OCR-capable language pack in Windows Settings > Time & language > Language & region.";
            return null;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static Language FindMatchingAvailableLanguage(IReadOnlyList<Language> available, string requestedTag)
        {
            if (available == null || available.Count == 0 || string.IsNullOrWhiteSpace(requestedTag))
            {
                return null;
            }

            // 1. Case-insensitive exact tag match (e.g. "en-us" -> "en-US")
            for (int i = 0; i < available.Count; i++)
            {
                Language lang = available[i];
                if (lang != null && string.Equals(lang.LanguageTag, requestedTag, StringComparison.OrdinalIgnoreCase))
                {
                    return lang;
                }
            }

            // 2. Installed tag has requestedTag as subtag prefix (e.g. "en" -> "en-US")
            string requestedPrefix = requestedTag + "-";
            for (int i = 0; i < available.Count; i++)
            {
                Language lang = available[i];
                if (lang != null && !string.IsNullOrEmpty(lang.LanguageTag) &&
                    lang.LanguageTag.StartsWith(requestedPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    return lang;
                }
            }

            // 3. Requested tag has installed tag as subtag prefix (e.g. "ru-RU" -> "ru")
            for (int i = 0; i < available.Count; i++)
            {
                Language lang = available[i];
                if (lang != null && !string.IsNullOrEmpty(lang.LanguageTag) &&
                    requestedTag.StartsWith(lang.LanguageTag + "-", StringComparison.OrdinalIgnoreCase))
                {
                    return lang;
                }
            }

            return null;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static string FormatAvailableLanguages(IReadOnlyList<Language> available)
        {
            if (available == null || available.Count == 0)
            {
                return "none";
            }

            List<string> tags = new List<string>();
            for (int i = 0; i < available.Count; i++)
            {
                Language lang = available[i];
                if (lang != null && !string.IsNullOrEmpty(lang.LanguageTag))
                {
                    tags.Add(lang.LanguageTag);
                }
            }

            return tags.Count > 0 ? string.Join(", ", tags.ToArray()) : "none";
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static SoftwareBitmap CreateSoftwareBitmapWinRt(byte[] bgraBytes, int width, int height)
        {
            using (DataWriter writer = new DataWriter())
            {
                writer.WriteBytes(bgraBytes);
                IBuffer buffer = writer.DetachBuffer();
                return SoftwareBitmap.CreateCopyFromBuffer(
                    buffer,
                    BitmapPixelFormat.Bgra8,
                    width,
                    height,
                    BitmapAlphaMode.Ignore);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static T WaitAsyncOperationWinRt<T>(IAsyncOperation<T> op, int timeoutMs)
        {
            if (op == null)
            {
                throw new InvalidOperationException("WinRT async operation was null.");
            }

            object signalLock = new object();
            bool closed = false;
            ManualResetEvent done = null;

            try
            {
                if (op.Status == AsyncStatus.Started)
                {
                    done = new ManualResetEvent(false);
                    op.Completed = delegate(IAsyncOperation<T> info, AsyncStatus status)
                    {
                        lock (signalLock)
                        {
                            if (!closed)
                            {
                                done.Set();
                            }
                        }
                    };

                    if (op.Status == AsyncStatus.Started)
                    {
                        if (!done.WaitOne(timeoutMs))
                        {
                            try
                            {
                                op.Cancel();
                            }
                            catch
                            {
                            }
                            throw new TimeoutException("Windows OCR operation timed out after " + timeoutMs + " ms.");
                        }
                    }
                }

                AsyncStatus finalStatus = op.Status;
                if (finalStatus == AsyncStatus.Completed)
                {
                    return op.GetResults();
                }

                if (finalStatus == AsyncStatus.Canceled)
                {
                    throw new OperationCanceledException("Windows OCR operation was canceled.");
                }

                Exception err = op.ErrorCode;
                if (err != null)
                {
                    throw err;
                }

                throw new InvalidOperationException("Windows OCR operation failed with status: " + finalStatus.ToString());
            }
            finally
            {
                if (done != null)
                {
                    lock (signalLock)
                    {
                        closed = true;
                        done.Close();
                    }
                }

                try
                {
                    if (op.Status != AsyncStatus.Started)
                    {
                        op.Close();
                    }
                }
                catch
                {
                }
            }
        }

        private static T ExecuteOnMta<T>(Func<T> work, int timeoutMs)
        {
            if (Thread.CurrentThread.GetApartmentState() == ApartmentState.MTA)
            {
                return work();
            }

            object signalLock = new object();
            bool closed = false;
            ManualResetEvent done = new ManualResetEvent(false);
            T result = default(T);
            Exception captured = null;

            try
            {
                bool queued = ThreadPool.QueueUserWorkItem(
                    delegate
                    {
                        try
                        {
                            result = work();
                        }
                        catch (Exception ex)
                        {
                            captured = ex;
                        }
                        finally
                        {
                            lock (signalLock)
                            {
                                if (!closed)
                                {
                                    done.Set();
                                }
                            }
                        }
                    });

                if (!queued)
                {
                    throw new InvalidOperationException("Failed to queue OCR work item onto MTA thread pool.");
                }

                int outerTimeoutMs = timeoutMs > (int.MaxValue - 5000) ? int.MaxValue : (timeoutMs + 5000);
                if (!done.WaitOne(outerTimeoutMs))
                {
                    throw new TimeoutException("Windows OCR worker timed out after " + outerTimeoutMs + " ms.");
                }

                if (captured != null)
                {
                    ExceptionDispatchInfo.Capture(captured).Throw();
                }

                return result;
            }
            finally
            {
                lock (signalLock)
                {
                    closed = true;
                    done.Close();
                }
            }
        }

        private static byte[] ExtractBgraBytes(Bitmap bmp)
        {
            int width = bmp.Width;
            int height = bmp.Height;

            try
            {
                return LockAndCopyBgra32(bmp, width, height);
            }
            catch
            {
                // Fallback for exotic/indexed pixel formats that fail direct LockBits conversion.
                using (Bitmap converted = new Bitmap(width, height, PixelFormat.Format32bppArgb))
                {
                    using (Graphics g = Graphics.FromImage(converted))
                    {
                        g.Clear(Color.White);
                        g.DrawImage(bmp, 0, 0, width, height);
                    }
                    return LockAndCopyBgra32(converted, width, height);
                }
            }
        }

        private static byte[] LockAndCopyBgra32(Bitmap bmp, int width, int height)
        {
            long totalBytesLong = (long)width * (long)height * 4L;
            if (totalBytesLong <= 0 || totalBytesLong > (long)int.MaxValue)
            {
                throw new ArgumentOutOfRangeException("bmp", "Bitmap byte size exceeds supported buffer limits.");
            }

            int rowBytes = width * 4;
            byte[] bytes = new byte[(int)totalBytesLong];
            Rectangle rect = new Rectangle(0, 0, width, height);
            BitmapData data = bmp.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                int stride = data.Stride;
                if (stride == rowBytes)
                {
                    Marshal.Copy(data.Scan0, bytes, 0, bytes.Length);
                }
                else
                {
                    long scan0 = data.Scan0.ToInt64();
                    for (int y = 0; y < height; y++)
                    {
                        IntPtr rowPtr = new IntPtr(scan0 + (long)y * (long)stride);
                        Marshal.Copy(rowPtr, bytes, y * rowBytes, rowBytes);
                    }
                }
            }
            finally
            {
                bmp.UnlockBits(data);
            }

            return bytes;
        }

        private static Rectangle ScaleAndClampRect(
            Windows.Foundation.Rect rect,
            double scaleX,
            double scaleY,
            int maxWidth,
            int maxHeight)
        {
            if (rect.IsEmpty ||
                double.IsNaN(rect.X) || double.IsNaN(rect.Y) ||
                double.IsNaN(rect.Width) || double.IsNaN(rect.Height) ||
                double.IsInfinity(rect.X) || double.IsInfinity(rect.Y) ||
                double.IsInfinity(rect.Width) || double.IsInfinity(rect.Height) ||
                rect.Width <= 0.0 || rect.Height <= 0.0 ||
                maxWidth <= 0 || maxHeight <= 0)
            {
                return Rectangle.Empty;
            }

            double leftD = rect.X * scaleX;
            double topD = rect.Y * scaleY;
            double rightD = (rect.X + rect.Width) * scaleX;
            double bottomD = (rect.Y + rect.Height) * scaleY;

            int x = ClampInt((int)Math.Floor(leftD), 0, maxWidth);
            int y = ClampInt((int)Math.Floor(topD), 0, maxHeight);
            int right = ClampInt((int)Math.Ceiling(rightD), x, maxWidth);
            int bottom = ClampInt((int)Math.Ceiling(bottomD), y, maxHeight);

            int w = right - x;
            int h = bottom - y;
            if (w <= 0 || h <= 0)
            {
                return Rectangle.Empty;
            }

            return new Rectangle(x, y, w, h);
        }

        private static int ClampInt(int value, int min, int max)
        {
            if (value < min) return min;
            if (value > max) return max;
            return value;
        }
    }
}
