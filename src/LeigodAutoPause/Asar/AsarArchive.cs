using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LeigodAutoPause.Asar;

/// <summary>
/// 纯 C# 实现的 Electron ASAR 档案读写器（零 Node.js / 外部工具依赖，兼容 .NET 10 Native AOT）。
/// </summary>
internal static class AsarArchive
{
    // Electron ASAR integrity 分块校验步长：固定 4 MiB（单位：字节）。
    private const int IntegrityBlockSize = 4 * 1024 * 1024;

    /// <summary>
    /// 已解析的 ASAR 头部信息。
    /// <paramref name="Root"/> 为目录树 JSON 根对象；
    /// <paramref name="DataOffset"/> 为文件数据区相对档案开头的起始字节偏移（等于 8 + HeaderSize）；
    /// <paramref name="HeaderSize"/> 为外层 Pickle 头记录的头部总字节长度。
    /// </summary>
    public sealed record AsarHeader(JsonObject Root, long DataOffset, uint HeaderSize);

    /// <summary>
    /// 从磁盘文件打开 ASAR 并解析头部 JSON 索引与数据区起始偏移。
    /// 以只读共享模式打开，避免与尚未退出的进程读取冲突。
    /// </summary>
    public static AsarHeader ReadHeader(string asarPath)
    {
        using var fs = new FileStream(asarPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        return ReadHeader(fs);
    }

    /// <summary>
    /// 从当前流位置解析 Electron ASAR 双层 Chromium Pickle 头部。
    /// 头部校验失败或根 JSON 不是对象时抛出 <see cref="InvalidDataException"/>。
    /// </summary>
    public static AsarHeader ReadHeader(Stream stream)
    {
        Span<byte> hdr = stackalloc byte[16];
        stream.ReadExactly(hdr);

        // Electron ASAR 头部为双层 Chromium Pickle：前 4 字节固定为 sizePickle 载荷长度 4，随后依次是 headerSize、headerStringPickleLen、jsonByteLen。
        // 示例（雷神 11.3.3.6 app.asar）：jsonLen=113361 -> 4 字节对齐 aligned=113364 -> headerPayload=113368 -> headerSize=113372 -> dataOffset=113380。
        uint sizePicklePayload = BinaryPrimitives.ReadUInt32LittleEndian(hdr[0..4]);
        uint headerSize = BinaryPrimitives.ReadUInt32LittleEndian(hdr[4..8]);
        uint headerStringPickleLen = BinaryPrimitives.ReadUInt32LittleEndian(hdr[8..12]);
        uint jsonByteLen = BinaryPrimitives.ReadUInt32LittleEndian(hdr[12..16]);

        // 校验 Pickle 结构自洽，防止传入损坏文件或非 ASAR 二进制导致超大内存分配。
        if (sizePicklePayload != 4 || jsonByteLen == 0 || jsonByteLen > headerStringPickleLen || headerSize < jsonByteLen + 8)
        {
            throw new InvalidDataException($"Invalid ASAR header pickle: [{sizePicklePayload}, {headerSize}, {headerStringPickleLen}, {jsonByteLen}]");
        }

        // 读取并解析目录树 JSON，计算真实数据区起始偏移（跳过前 8 字节外层 Pickle 头）。
        byte[] jsonBytes = new byte[jsonByteLen];
        stream.ReadExactly(jsonBytes);

        JsonNode? parsed = JsonNode.Parse(jsonBytes);
        if (parsed is not JsonObject root)
        {
            throw new InvalidDataException("ASAR header JSON root is not an object.");
        }

        long dataOffset = 8L + headerSize;
        return new AsarHeader(root, dataOffset, headerSize);
    }

    /// <summary>
    /// 按相对路径读取 ASAR 内指定文件的原始字节。
    /// 若节点标记为 <c>unpacked: true</c>，则转从同级 <c>.unpacked</c> 目录读取实际文件；
    /// 文件不存在时抛出 <see cref="FileNotFoundException"/>。
    /// </summary>
    public static byte[] ReadFileBytes(string asarPath, string relativePath)
    {
        using var fs = new FileStream(asarPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        AsarHeader header = ReadHeader(fs);
        JsonObject? node = FindNode(header.Root, relativePath);
        if (node is null)
        {
            throw new FileNotFoundException($"File not found in ASAR: {relativePath}");
        }

        // Electron 会将原生 .node 插件等文件解包存放于 app.asar.unpacked 目录，头部不记录 offset。
        if (node["unpacked"]?.GetValue<bool>() == true)
        {
            string unpackedPath = Path.Combine(asarPath + ".unpacked", relativePath.Replace('/', Path.DirectorySeparatorChar));
            return File.ReadAllBytes(unpackedPath);
        }

        // 按 dataOffset + offset 精确定位并一次性读满声明字节数。
        long offset = ParseOffset(node["offset"]);
        int size = node["size"]?.GetValue<int>() ?? throw new InvalidDataException($"Missing size for ASAR entry: {relativePath}");
        fs.Position = header.DataOffset + offset;
        byte[] buffer = new byte[size];
        fs.ReadExactly(buffer);
        return buffer;
    }

    /// <summary>
    /// 按 UTF-8 解码读取 ASAR 内指定文本文件的内容。
    /// </summary>
    public static string ReadFileText(string asarPath, string relativePath)
    {
        byte[] bytes = ReadFileBytes(asarPath, relativePath);
        return Encoding.UTF8.GetString(bytes);
    }

    /// <summary>
    /// 在不修改其余文件内容的前提下替换指定内部文件，自动重排所有 offset 并重算目标文件的 SHA256 integrity。
    /// 整个过程先写入同目录临时文件再原子覆盖原包，避免中途异常或断电损坏雷神主包。
    /// 目标路径不存在或属于 unpacked 外部文件时抛出 <see cref="FileNotFoundException"/>。
    /// </summary>
    public static void ReplaceFile(string asarPath, string relativePath, byte[] newContent)
    {
        string normalizedTarget = NormalizePath(relativePath);
        string dir = Path.GetDirectoryName(asarPath) ?? ".";
        string tempPath = Path.Combine(dir, Path.GetFileName(asarPath) + ".leigod_tmp");

        try
        {
            using (var src = new FileStream(asarPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                // 第一阶段：解析原包头部并递归收集所有打包文件（自动跳过 unpacked 与符号链接节点）。
                AsarHeader header = ReadHeader(src);
                var entries = new List<PackedEntry>();
                CollectPackedEntries(header.Root, string.Empty, entries);

                PackedEntry? targetEntry = entries.FirstOrDefault(e =>
                    string.Equals(e.Path, normalizedTarget, StringComparison.Ordinal));
                if (targetEntry is null)
                {
                    throw new FileNotFoundException($"Target file not found (or unpacked) in ASAR: {relativePath}");
                }

                // 第二阶段：按原 offset 升序重排新偏移，流式拷贝时既保持原包物理布局又避免反复大跨度寻道。
                entries.Sort((a, b) => a.OriginalOffset.CompareTo(b.OriginalOffset));

                long newOffsetCursor = 0;
                foreach (PackedEntry entry in entries)
                {
                    entry.NewOffset = newOffsetCursor;
                    if (ReferenceEquals(entry, targetEntry))
                    {
                        entry.Node["size"] = newContent.Length;
                        // 若原包启用了 Electron 块级完整性字段，同步刷新 hash 与 blocks，避免校验失配。
                        if (entry.Node["integrity"] is JsonObject integrity)
                        {
                            UpdateIntegrity(integrity, newContent);
                        }
                        newOffsetCursor += newContent.Length;
                    }
                    else
                    {
                        newOffsetCursor += entry.OriginalSize;
                    }

                    entry.Node["offset"] = entry.NewOffset.ToString();
                }

                // 第三阶段：重新序列化头部 JSON，计算 4 字节对齐长度并写出 16 字节双层 Pickle 头与零填充。
                byte[] newJsonBytes = SerializeJsonCompact(header.Root);
                // 按 4 字节边界向上对齐（如 113361 -> 113364），满足 Chromium Pickle 字符串载荷对齐要求。
                int alignedJsonLen = (newJsonBytes.Length + 3) & ~3;
                uint headerPayloadSize = (uint)(alignedJsonLen + 4);
                uint headerSize = (uint)(alignedJsonLen + 8);

                using var dst = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920);
                Span<byte> hdr = stackalloc byte[16];
                BinaryPrimitives.WriteUInt32LittleEndian(hdr[0..4], 4);
                BinaryPrimitives.WriteUInt32LittleEndian(hdr[4..8], headerSize);
                BinaryPrimitives.WriteUInt32LittleEndian(hdr[8..12], headerPayloadSize);
                BinaryPrimitives.WriteUInt32LittleEndian(hdr[12..16], (uint)newJsonBytes.Length);
                dst.Write(hdr);
                dst.Write(newJsonBytes);

                int pad = alignedJsonLen - newJsonBytes.Length;
                if (pad > 0)
                {
                    Span<byte> zeros = stackalloc byte[4];
                    zeros.Clear();
                    dst.Write(zeros[..pad]);
                }

                // 第四阶段：按序写出数据区，目标文件替换为新字节，其余文件从原包精确复制。
                byte[] copyBuf = new byte[81920];
                foreach (PackedEntry entry in entries)
                {
                    if (ReferenceEquals(entry, targetEntry))
                    {
                        dst.Write(newContent);
                    }
                    else if (entry.OriginalSize > 0)
                    {
                        src.Position = header.DataOffset + entry.OriginalOffset;
                        CopyExactBytes(src, dst, entry.OriginalSize, copyBuf);
                    }
                }

                dst.Flush();
            }

            // 第五阶段：确保读写句柄均已关闭后再原子覆盖原包。
            File.Move(tempPath, asarPath, overwrite: true);
        }
        catch
        {
            try
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch
            {
                // 临时文件清理失败不覆盖主异常。
            }
            throw;
        }
    }

    /// <summary>
    /// 根据内存中的路径与字节映射构建合成 ASAR 档案（主要用于单元测试构造样本）。
    /// </summary>
    public static void BuildSyntheticArchive(string outputPath, IReadOnlyDictionary<string, byte[]> files, bool includeIntegrity = true)
    {
        var root = new JsonObject();
        var filesObj = new JsonObject();
        root["files"] = filesObj;

        var ordered = new List<(string Path, byte[] Data)>();
        long offset = 0;

        // 按路径逐级创建目录节点，同时计算文件在数据区中的连续偏移并可选生成 integrity。
        foreach ((string rawPath, byte[] data) in files)
        {
            string norm = NormalizePath(rawPath);
            string[] parts = norm.Split('/');
            JsonObject current = filesObj;
            for (int i = 0; i < parts.Length - 1; i++)
            {
                if (current[parts[i]] is not JsonObject dirNode)
                {
                    dirNode = new JsonObject { ["files"] = new JsonObject() };
                    current[parts[i]] = dirNode;
                }
                current = (JsonObject)dirNode["files"]!;
            }

            var fileNode = new JsonObject
            {
                ["size"] = data.Length,
                ["offset"] = offset.ToString()
            };
            if (includeIntegrity)
            {
                var integrity = new JsonObject();
                UpdateIntegrity(integrity, data);
                fileNode["integrity"] = integrity;
            }

            current[parts[^1]] = fileNode;
            ordered.Add((norm, data));
            offset += data.Length;
        }

        // 序列化 JSON 并写出 16 字节双层 Pickle 头部与对齐零填充。
        byte[] jsonBytes = SerializeJsonCompact(root);
        int alignedJsonLen = (jsonBytes.Length + 3) & ~3;
        uint headerPayloadSize = (uint)(alignedJsonLen + 4);
        uint headerSize = (uint)(alignedJsonLen + 8);

        using var dst = new FileStream(outputPath, FileMode.Create, FileAccess.Write, FileShare.None);
        Span<byte> hdr = stackalloc byte[16];
        BinaryPrimitives.WriteUInt32LittleEndian(hdr[0..4], 4);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr[4..8], headerSize);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr[8..12], headerPayloadSize);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr[12..16], (uint)jsonBytes.Length);
        dst.Write(hdr);
        dst.Write(jsonBytes);
        int pad = alignedJsonLen - jsonBytes.Length;
        if (pad > 0)
        {
            Span<byte> zeros = stackalloc byte[4];
            zeros.Clear();
            dst.Write(zeros[..pad]);
        }

        // 按与头部偏移一致的顺序依次追加文件字节。
        foreach ((_, byte[] data) in ordered)
        {
            dst.Write(data);
        }
    }

    /// <summary>
    /// 按 Electron ASAR 规范重算单文件的 SHA256 总哈希与 4MiB 分块哈希列表。
    /// </summary>
    private static void UpdateIntegrity(JsonObject integrity, byte[] content)
    {
        integrity["algorithm"] = "SHA256";
        integrity["blockSize"] = IntegrityBlockSize;
        integrity["hash"] = Convert.ToHexStringLower(SHA256.HashData(content));

        var blocks = new JsonArray();
        // 显式强转 JsonNode 以命中非泛型 Add(JsonNode?)，避免 Native AOT 触发 IL2026/IL3050 裁剪警告。
        if (content.Length == 0)
        {
            // Electron 规范下空文件仍需保留一项空字节 SHA256 块哈希。
            blocks.Add((JsonNode)JsonValue.Create(Convert.ToHexStringLower(SHA256.HashData(ReadOnlySpan<byte>.Empty))));
        }
        else
        {
            for (int pos = 0; pos < content.Length; pos += IntegrityBlockSize)
            {
                int chunkLen = Math.Min(IntegrityBlockSize, content.Length - pos);
                string blockHash = Convert.ToHexStringLower(SHA256.HashData(content.AsSpan(pos, chunkLen)));
                blocks.Add((JsonNode)JsonValue.Create(blockHash));
            }
        }
        integrity["blocks"] = blocks;
    }

    /// <summary>
    /// 递归遍历 ASAR 目录树，仅收集真实存储在档案数据区内的普通文件节点。
    /// 自动跳过目录本身、符号链接（link）以及外部解包文件（unpacked）。
    /// </summary>
    private static void CollectPackedEntries(JsonObject node, string currentPath, List<PackedEntry> output)
    {
        if (node["files"] is not JsonObject children)
        {
            return;
        }

        foreach (var kv in children)
        {
            if (kv.Value is not JsonObject child)
            {
                continue;
            }

            string childPath = string.IsNullOrEmpty(currentPath) ? kv.Key : $"{currentPath}/{kv.Key}";
            if (child["files"] is JsonObject)
            {
                CollectPackedEntries(child, childPath, output);
                continue;
            }

            if (child["link"] is not null || child["unpacked"]?.GetValue<bool>() == true)
            {
                continue;
            }

            if (child["offset"] is null || child["size"] is null)
            {
                continue;
            }

            output.Add(new PackedEntry(
                childPath,
                child,
                ParseOffset(child["offset"]),
                child["size"]!.GetValue<long>()));
        }
    }

    /// <summary>
    /// 按规范化后的路径段逐层在头部 JSON 树中定位目标节点，未命中时返回 null。
    /// </summary>
    private static JsonObject? FindNode(JsonObject root, string relativePath)
    {
        string[] segments = NormalizePath(relativePath).Split('/');
        JsonObject? current = root;
        foreach (string seg in segments)
        {
            if (current?["files"] is not JsonObject files || files[seg] is not JsonObject next)
            {
                return null;
            }
            current = next;
        }
        return current;
    }

    /// <summary>
    /// 统一将路径分隔符转为正斜杠并去掉首尾斜杠，匹配 ASAR 目录树键名规则。
    /// </summary>
    private static string NormalizePath(string path) =>
        path.Replace('\\', '/').Trim('/');

    /// <summary>
    /// 兼容 ASAR 规范中字符串形式或整数形式的 offset 字段，异常值时抛出 <see cref="InvalidDataException"/>。
    /// </summary>
    private static long ParseOffset(JsonNode? node)
    {
        if (node is null)
        {
            throw new InvalidDataException("ASAR entry missing offset.");
        }

        if (node is JsonValue val)
        {
            if (val.TryGetValue<string>(out string? s) && long.TryParse(s, out long parsed))
            {
                return parsed;
            }
            if (val.TryGetValue<long>(out long num))
            {
                return num;
            }
        }

        throw new InvalidDataException($"Invalid ASAR offset value: {node.ToJsonString()}");
    }

    /// <summary>
    /// 以紧凑格式序列化头部 JSON，并使用宽松编码器保留原始字符以减小头部体积。
    /// </summary>
    private static byte[] SerializeJsonCompact(JsonObject root)
    {
        using var ms = new MemoryStream();
        using (var writer = new Utf8JsonWriter(ms, new JsonWriterOptions
        {
            Indented = false,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        }))
        {
            root.WriteTo(writer);
        }
        return ms.ToArray();
    }

    /// <summary>
    /// 从源流精确复制指定字节数到目标流；源流提前结束时抛出 <see cref="EndOfStreamException"/> 以防写出截断档案。
    /// </summary>
    private static void CopyExactBytes(Stream src, Stream dst, long count, byte[] buffer)
    {
        long remaining = count;
        while (remaining > 0)
        {
            int toRead = (int)Math.Min(buffer.Length, remaining);
            int read = src.Read(buffer, 0, toRead);
            if (read <= 0)
            {
                throw new EndOfStreamException("Unexpected end of ASAR stream while copying entry.");
            }
            dst.Write(buffer, 0, read);
            remaining -= read;
        }
    }

    /// <summary>
    /// 表示一条实际打包在 ASAR 数据区内的文件索引项，用于在重写过程中维持旧偏移到新偏移的映射。
    /// </summary>
    private sealed class PackedEntry(string path, JsonObject node, long originalOffset, long originalSize)
    {
        // 规范化后的 ASAR 内部相对路径（正斜杠分隔）。
        public string Path { get; } = path;
        // 指向头部 JSON 树中的原节点引用，用于原地更新 size、offset 与 integrity。
        public JsonObject Node { get; } = node;
        // 原档案数据区中的相对字节偏移。
        public long OriginalOffset { get; } = originalOffset;
        // 原文件字节长度。
        public long OriginalSize { get; } = originalSize;
        // 重排后的目标字节偏移，在写出数据区之前计算赋值。
        public long NewOffset { get; set; }
    }
}
