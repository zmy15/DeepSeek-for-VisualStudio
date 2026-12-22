using System;
using System.IO;
using System.Windows.Media.Imaging;

namespace DeepSeek_v4_for_VisualStudio.Utils
{
    /// <summary>
    /// 本地图片引用编解码：会话落盘只保存图片路径（编码为 <c>local-image:</c> + 绝对路径的标记），
    /// 显示/发送时再从路径读文件重新生成 data URI，避免把 base64 写进会话文件。
    /// </summary>
    internal static class LocalImageRef
    {
        /// <summary>路径标记前缀，用于与 data URI / http URL 区分。</summary>
        public const string PathMarkerPrefix = "local-image:";

        /// <summary>
        /// 单张图片允许的最大字节数，与 <c>BuildVisionContent</c> 的限制保持一致。
        /// </summary>
        private const long MaxImageBytes = 32L * 1024 * 1024;

        /// <summary>
        /// 把本地图片的绝对路径编码为可落盘的路径标记。
        /// </summary>
        /// <param name="imagePath">图片的本地绝对路径。</param>
        /// <returns>带前缀的路径标记字符串。</returns>
        public static string EncodePathMarker(string imagePath)
            => PathMarkerPrefix + imagePath;

        /// <summary>
        /// 判断给定字符串是否为本地路径标记。
        /// </summary>
        /// <param name="value">待判定的 url 字段值，可为 null。</param>
        /// <returns>是路径标记返回 true。</returns>
        public static bool IsPathMarker(string? value)
            => value != null
               && value.StartsWith(PathMarkerPrefix, StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// 尝试从路径标记中取出本地图片路径。
        /// </summary>
        /// <param name="url">可能的路径标记（<c>local-image:</c> + 路径）。</param>
        /// <param name="imagePath">解析出的本地路径；解析失败时为空字符串。</param>
        /// <returns>成功解析出非空路径时返回 true。</returns>
        public static bool TryDecodePathMarker(string? url, out string imagePath)
        {
            imagePath = string.Empty;
            if (!IsPathMarker(url)) return false;

            string path = url!.Substring(PathMarkerPrefix.Length);
            if (string.IsNullOrWhiteSpace(path)) return false;

            imagePath = path;
            return true;
        }

        /// <summary>
        /// 按扩展名推断图片的 MIME 类型（与 <c>BuildVisionContent</c> 的判定一致）。
        /// </summary>
        /// <param name="imagePath">图片路径。</param>
        /// <returns>MIME 类型；不支持的扩展名返回 null。</returns>
        public static string? GetImageMediaType(string? imagePath)
        {
            if (string.IsNullOrWhiteSpace(imagePath)) return null;

            string lower = imagePath.ToLowerInvariant();
            if (lower.EndsWith(".png")) return "image/png";
            if (lower.EndsWith(".jpg") || lower.EndsWith(".jpeg")) return "image/jpeg";
            if (lower.EndsWith(".gif")) return "image/gif";
            if (lower.EndsWith(".webp")) return "image/webp";
            return null;
        }

        /// <summary>
        /// 从本地图片文件生成 data URI。
        /// <para>
        /// 文件不存在、扩展名不支持或超过 32MiB 限制时返回 null，由调用方决定降级方式
        /// （例如换成占位文本），不抛异常。
        /// </para>
        /// </summary>
        /// <param name="imagePath">图片的本地绝对路径。</param>
        /// <returns>可直接放进 <c>image_url.url</c> 的 data URI；失败返回 null。</returns>
        public static string? TryBuildDataUriFromFile(string? imagePath)
        {
            if (string.IsNullOrWhiteSpace(imagePath)) return null;

            string? mediaType = GetImageMediaType(imagePath);
            if (mediaType == null) return null;

            try
            {
                var info = new FileInfo(imagePath);
                if (!info.Exists) return null;
                if (info.Length > MaxImageBytes) return null;

                byte[] bytes = File.ReadAllBytes(imagePath);
                return $"data:{mediaType};base64,{Convert.ToBase64String(bytes)}";
            }
            catch
            {
                // 读盘失败（被占用、无权限等）同样按「无法还原」处理，由调用方降级。
                return null;
            }
        }

        /// <summary>
        /// 从本地图片文件生成 96px PNG 缩略图 data URI（用于聊天气泡预览）。
        /// <para>
        /// 缩略图 base64 不落盘（树写盘时排除 <see cref="ChatMessage.AttachedImageDataUris"/>），
        /// 加载历史后由渲染层按 <c>AttachedImagePaths</c> 现场重建。
        /// </para>
        /// </summary>
        /// <param name="imagePath">图片的本地绝对路径。</param>
        /// <returns>缩略图 data URI；文件不存在或生成失败时返回 null。</returns>
        public static string? TryBuildThumbnailDataUri(string? imagePath)
        {
            if (string.IsNullOrWhiteSpace(imagePath)) return null;

            try
            {
                if (!File.Exists(imagePath)) return null;

                var bitmap = new BitmapImage();
                bitmap.BeginInit();
                bitmap.CacheOption = BitmapCacheOption.OnLoad;
                bitmap.CreateOptions = BitmapCreateOptions.IgnoreImageCache;
                bitmap.DecodePixelWidth = 96;
                bitmap.UriSource = new Uri(imagePath, UriKind.Absolute);
                bitmap.EndInit();

                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(bitmap));
                using var stream = new MemoryStream();
                encoder.Save(stream);
                return "data:image/png;base64," + Convert.ToBase64String(stream.ToArray());
            }
            catch
            {
                return null;
            }
        }
    }
}
