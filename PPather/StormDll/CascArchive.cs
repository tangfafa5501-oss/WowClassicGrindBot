using Microsoft.Extensions.Logging;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using TACTSharp;

namespace StormDll;

internal sealed class CascArchive
{
    public const string FdidPrefix = "fdid:";

    // Verified FileDataIDs for WoW Forever / Classic Era continent WDTs (from local CASC Map.db2).
    private static readonly Dictionary<string, uint> KnownPathToFdid = new(StringComparer.OrdinalIgnoreCase)
    {
        [@"World\Maps\Azeroth\Azeroth.wdt"] = 775971,
        [@"World\Maps\Kalimdor\Kalimdor.wdt"] = 782779,
        [@"World\Maps\2991\2991.wdt"] = 7198644,
    };

    private readonly ILogger logger;
    private readonly BuildInstance build;
    private readonly object sync = new();

    public string BaseDir { get; }
    public string Product { get; }
    public string Version { get; }

    public CascArchive(ILogger logger, string baseDir, string product)
    {
        this.logger = logger;
        BaseDir = baseDir;
        Product = product;

        string buildInfoPath = Path.Combine(baseDir, ".build.info");
        if (!File.Exists(buildInfoPath))
            throw new FileNotFoundException($"CASC .build.info not found at {buildInfoPath}");

        string[] lines = File.ReadAllLines(buildInfoPath);
        if (lines.Length < 2)
            throw new InvalidDataException($"Empty .build.info at {buildInfoPath}");

        string[] headers = lines[0].Split('|').Select(h => h.Split('!')[0]).ToArray();
        int idxBuild = Array.IndexOf(headers, "Build Key");
        int idxCdn = Array.IndexOf(headers, "CDN Key");
        int idxProduct = Array.IndexOf(headers, "Product");
        int idxVersion = Array.IndexOf(headers, "Version");
        int idxBranch = Array.IndexOf(headers, "Branch");

        string? buildKey = null;
        string? cdnKey = null;
        string? version = null;
        string? branch = null;

        for (int i = 1; i < lines.Length; i++)
        {
            if (string.IsNullOrWhiteSpace(lines[i]))
                continue;

            string[] cols = lines[i].Split('|');
            if (cols.Length <= Math.Max(idxBuild, Math.Max(idxCdn, idxProduct)))
                continue;

            if (string.IsNullOrEmpty(product) ||
                cols[idxProduct].Equals(product, StringComparison.OrdinalIgnoreCase))
            {
                buildKey = cols[idxBuild];
                cdnKey = cols[idxCdn];
                version = idxVersion >= 0 && idxVersion < cols.Length ? cols[idxVersion] : "unknown";
                branch = idxBranch >= 0 && idxBranch < cols.Length ? cols[idxBranch] : "cn";
                Product = cols[idxProduct];
                break;
            }
        }

        if (string.IsNullOrEmpty(buildKey) || string.IsNullOrEmpty(cdnKey))
            throw new InvalidOperationException($"Product '{product}' not found in {buildInfoPath}");

        Version = version ?? "unknown";

        build = new BuildInstance();
        build.Settings.BaseDir = baseDir;
        build.Settings.Product = Product;
        build.Settings.Region = string.IsNullOrEmpty(branch) ? "cn" : branch;
        build.Settings.Locale = RootInstance.LocaleFlags.zhCN;

        build.LoadConfigs(buildKey, cdnKey);
        build.Load();

        logger.LogInformation("CASC archive opened: {BaseDir} (product={Product}, version={Version})",
            baseDir, Product, Version);
    }

    public static bool TryParseFdid(ReadOnlySpan<char> fileName, out uint fdid)
    {
        if (fileName.StartsWith(FdidPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return uint.TryParse(fileName[FdidPrefix.Length..], out fdid);
        }

        if (KnownPathToFdid.TryGetValue(fileName.ToString(), out fdid))
            return true;

        fdid = 0;
        return false;
    }

    public bool HasFile(ReadOnlySpan<char> fileName)
    {
        if (!TryParseFdid(fileName, out uint fdid) || fdid == 0)
            return false;

        lock (sync)
        {
            return build.Root != null && build.Root.FileExists(fdid);
        }
    }

    public MpqFileStream GetStream(ReadOnlySpan<char> fileName)
    {
        if (!TryParseFdid(fileName, out uint fdid) || fdid == 0)
            throw new FileNotFoundException($"CASC fileName not mapped to FileDataID: {fileName}");

        byte[] data;
        lock (sync)
        {
            data = build.OpenFileByFDID(fdid);
        }

        return new MpqFileStream(data);
    }

    public static void Close()
    {
        // BuildInstance uses memory-mapped/managed structures; nothing unmanaged to free.
    }
}
