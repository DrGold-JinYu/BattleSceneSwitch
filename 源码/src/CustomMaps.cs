using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace BattleSceneSwitchHost
{
    internal sealed class CustomMapLayer
    {
        public string Section;
        public string ImagePath;
        public float[] Position = { 0f, 0f, 0f };
        public float[] Rotation = { 0f, 0f, 0f };
        public float[] Scale = { 1f, 1f, 1f };
    }

    internal sealed class CustomMapInfo
    {
        public string Name;
        public string SourceFolder;
        public string JsonPath;
        public string JsonFileName;
        public List<string> ImagePaths = new List<string>();
        public List<CustomMapLayer> Layers = new List<CustomMapLayer>();
    }

    /// <summary>
    /// Imports a local custom background (the same JSON layout convention used by
    /// private-server custom maps: Name/Walls/Floors) into BattleSceneSwitch\custom_backgrounds.
    /// The native plugin builds the sprites; no private-server software is required.
    /// Only the JSON and referenced images are copied; images are also converted to
    /// raw RGBA for the native renderer.
    /// </summary>
    internal static class CustomMapPackage
    {
        public const string NamePrefix = "!custom_";
        private static readonly Regex NamePattern =
            new Regex("^!custom_[A-Za-z0-9_.-]{1,86}$", RegexOptions.CultureInvariant);
        private static readonly HashSet<string> ImageExtensions =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".png", ".jpg", ".jpeg" };

        public static bool IsValidName(string name)
        {
            return !string.IsNullOrEmpty(name) && name.Length <= 95 && NamePattern.IsMatch(name);
        }

        public static CustomMapInfo Inspect(string folder)
        {
            if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder))
                throw new FormatException("所选背景文件夹不存在。");

            string root = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string[] jsons = Directory.GetFiles(root, "*.json", SearchOption.TopDirectoryOnly);
            if (jsons.Length == 0)
                throw new FormatException("文件夹顶层没有找到 .json。请直接选择包含地图 JSON 与图片的那一层文件夹。");
            if (jsons.Length > 1)
                throw new FormatException("文件夹顶层找到多个 .json；请只保留一个自定义地图的 JSON。");

            string jsonPath = jsons[0];
            JVal rootVal;
            try { rootVal = JVal.Parse(File.ReadAllText(jsonPath)); }
            catch (Exception ex) { throw new FormatException("地图 JSON 解析失败：" + ex.Message); }
            if (rootVal.Kind != JKind.Object)
                throw new FormatException("地图 JSON 顶层必须是对象。");

            JVal nameVal = rootVal.Get("Name");
            if (nameVal == null || nameVal.Kind != JKind.String)
                throw new FormatException("地图 JSON 缺少字符串字段 Name。");
            string name = nameVal.StringValue ?? "";
            if (!IsValidName(name))
                throw new FormatException("地图 Name 必须以 !custom_ 开头，只使用 ASCII 字母/数字/_/-/.，总长度不超过 95。当前：" + name);

            CustomMapInfo info = new CustomMapInfo();
            info.Name = name;
            info.SourceFolder = root;
            info.JsonPath = jsonPath;
            info.JsonFileName = Path.GetFileName(jsonPath);

            bool any = false;
            any = CollectRefs(rootVal.Get("Walls"), "Walls", root, info) || any;
            any = CollectRefs(rootVal.Get("Floors"), "Floors", root, info) || any;
            if (!any) throw new FormatException("地图 JSON 的 Walls / Floors 至少要有一个图片引用。");
            return info;
        }

        private static bool CollectRefs(JVal list, string label, string root, CustomMapInfo info)
        {
            if (list == null) return false;
            if (list.Kind != JKind.Array) throw new FormatException(label + " 必须是数组。");
            bool any = false;
            for (int i = 0; i < list.Array.Count; i++)
            {
                JVal item = list.Array[i];
                string where = label + "[" + i.ToString() + "]";
                if (item == null || item.Kind != JKind.Object)
                    throw new FormatException(where + " 必须是对象。");
                JVal imageVal = item.Get("Image");
                if (imageVal == null || imageVal.Kind != JKind.String || string.IsNullOrEmpty(imageVal.StringValue))
                    throw new FormatException(where + ".Image 必须是非空字符串。");
                string imageName = imageVal.StringValue;
                if (Path.IsPathRooted(imageName) || imageName.IndexOf('\0') >= 0)
                    throw new FormatException(where + ".Image 必须是地图文件夹内的相对路径。");

                string full = Path.GetFullPath(Path.Combine(root, imageName.Replace('/', Path.DirectorySeparatorChar)));
                if (!full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    throw new FormatException(where + ".Image 不能走出地图文件夹：" + imageName);
                if (!File.Exists(full))
                    throw new FormatException(where + ".Image 引用的文件不存在：" + imageName);
                if (!ImageExtensions.Contains(Path.GetExtension(full)))
                    throw new FormatException(where + ".Image 只支持 png / jpg / jpeg：" + imageName);
                if (!ContainsPath(info.ImagePaths, full)) info.ImagePaths.Add(full);

                CustomMapLayer layer = new CustomMapLayer();
                layer.Section = label;
                layer.ImagePath = full;
                layer.Position = ReadVector(item, "Position", where, new float[] { 0f, 0f, 0f });
                layer.Rotation = ReadVector(item, "Rotation", where, new float[] { 0f, 0f, 0f });
                layer.Scale = ReadVector(item, "Scale", where, new float[] { 1f, 1f, 1f });
                info.Layers.Add(layer);
                any = true;
            }
            return any;
        }

        private static bool ContainsPath(List<string> paths, string value)
        {
            foreach (string p in paths)
                if (string.Equals(p, value, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        private static float[] ReadVector(JVal item, string key, string where, float[] fallback)
        {
            JVal v = item.Get(key);
            if (v == null) return fallback;
            if (v.Kind != JKind.Array || v.Array.Count != 3)
                throw new FormatException(where + "." + key + " 必须是三个数字的数组。");
            float[] arr = new float[3];
            for (int i = 0; i < 3; i++)
            {
                double n;
                if (!v.Array[i].TryDouble(out n) || double.IsNaN(n) || double.IsInfinity(n))
                    throw new FormatException(where + "." + key + "[" + i.ToString() + "] 必须是数字。");
                arr[i] = (float)n;
            }
            return arr;
        }

        public static string DestinationFolder(CustomMapInfo info, string dataRoot)
        {
            if (info == null) throw new ArgumentNullException("info");
            if (string.IsNullOrEmpty(dataRoot))
                throw new DirectoryNotFoundException("数据目录为空。");
            return Path.Combine(Path.GetFullPath(dataRoot), "custom_backgrounds", info.Name);
        }

        public static string Import(CustomMapInfo info, string dataRoot)
        {
            string dest = DestinationFolder(info, dataRoot);
            if (!string.Equals(Path.GetFullPath(info.SourceFolder), Path.GetFullPath(dest), StringComparison.OrdinalIgnoreCase))
            {
                Directory.CreateDirectory(dest);
                File.Copy(info.JsonPath, Path.Combine(dest, info.JsonFileName), true);
                foreach (string image in info.ImagePaths)
                {
                    string rel = image.Substring(info.SourceFolder.Length).TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                    string to = Path.Combine(dest, rel);
                    string parent = Path.GetDirectoryName(to);
                    if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
                    File.Copy(image, to, true);
                }
            }
            PrepareNativeLayout(info, dest);
            return info.Name;
        }

        private static void PrepareNativeLayout(CustomMapInfo info, string dest)
        {
            StringBuilder sb = new StringBuilder();
            sb.Append("version=1\n");
            sb.Append("name=").Append(info.Name).Append('\n');
            for (int i = 0; i < info.Layers.Count; i++)
            {
                CustomMapLayer layer = info.Layers[i];
                int w, h;
                byte[] rgba = DecodeRgba(layer.ImagePath, out w, out h);
                string rawName = "layer_" + i.ToString(CultureInfo.InvariantCulture) + ".raw";
                File.WriteAllBytes(Path.Combine(dest, rawName), rgba);
                sb.Append("layer\t").Append(layer.Section).Append('\t').Append(rawName)
                  .Append('\t').Append(w.ToString(CultureInfo.InvariantCulture))
                  .Append('\t').Append(h.ToString(CultureInfo.InvariantCulture));
                AppendVector(sb, layer.Position);
                AppendVector(sb, layer.Rotation);
                AppendVector(sb, layer.Scale);
                sb.Append('\n');
            }
            File.WriteAllText(Path.Combine(dest, "layout.tsv"), sb.ToString(), new UTF8Encoding(false));
        }

        private static void AppendVector(StringBuilder sb, float[] v)
        {
            for (int i = 0; i < 3; i++)
            {
                sb.Append('\t');
                sb.Append(v[i].ToString("R", CultureInfo.InvariantCulture));
            }
        }

        private static byte[] DecodeRgba(string path, out int width, out int height)
        {
            using (Bitmap source = new Bitmap(path))
            {
                width = source.Width;
                height = source.Height;
                if (width <= 0 || height <= 0 || width > 8192 || height > 8192 ||
                    (long)width * height > 16L * 1024 * 1024)
                    throw new FormatException("图片尺寸过大或无效：" + path);
                using (Bitmap bmp = new Bitmap(width, height, PixelFormat.Format32bppArgb))
                {
                    using (Graphics g = Graphics.FromImage(bmp))
                    {
                        g.Clear(Color.Transparent);
                        g.DrawImageUnscaled(source, 0, 0);
                    }
                    BitmapData data = bmp.LockBits(new Rectangle(0, 0, width, height),
                        ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
                    try
                    {
                        byte[] rgba = new byte[width * height * 4];
                        byte[] row = new byte[width * 4];
                        for (int y = 0; y < height; y++)
                        {
                            Marshal.Copy(IntPtr.Add(data.Scan0, (height - 1 - y) * data.Stride), row, 0, row.Length);
                            int dst = y * width * 4;
                            for (int x = 0; x < width; x++)
                            {
                                int s = x * 4;
                                rgba[dst + x * 4 + 0] = row[s + 2];
                                rgba[dst + x * 4 + 1] = row[s + 1];
                                rgba[dst + x * 4 + 2] = row[s + 0];
                                rgba[dst + x * 4 + 3] = row[s + 3];
                            }
                        }
                        return rgba;
                    }
                    finally { bmp.UnlockBits(data); }
                }
            }
        }
    }
}
