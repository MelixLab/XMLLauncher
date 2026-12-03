using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace LinxLauncher.Services;

public static partial class ImportService
{
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
    private static readonly Dictionary<string, ImportCategory> Personal = new(Names)
    {
        ["saves"] = ImportCategory.World, ["mods"] = ImportCategory.Mod, ["screenshots"] = ImportCategory.Screenshot,
        ["config"] = ImportCategory.Config, ["defaultconfigs"] = ImportCategory.Config, ["options.txt"] = ImportCategory.Config,
        ["optionsof.txt"] = ImportCategory.Config, ["optionsshaders.txt"] = ImportCategory.Config,
        ["servers.dat"] = ImportCategory.Server, ["resourcepacks"] = ImportCategory.ResourcePack, ["shaderpacks"] = ImportCategory.ShaderPack,
        ["skins"] = ImportCategory.Character, ["usercache.json"] = ImportCategory.Character, ["usernamecache.json"] = ImportCategory.Character
    };

    public static List<string> DetectCandidates()
    {
        var user = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var dirs = new[] { Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), user,
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), Path.Combine(user, "Desktop"),
            Path.Combine(user, "Documents"), Path.Combine(user, "Downloads") };
        return dirs.Select(p => Path.Combine(p, ".minecraft")).Distinct(Names)
            .Where(p => !Names.Equals(Path.TrimEndingDirectorySeparator(Paths.GameDir), p) && Directory.Exists(p)).ToList();
    }

    public static bool LooksLikeGameDir(string dir) => Directory.Exists(Path.Combine(dir, "versions")) ||
        Personal.Keys.Any(name => Path.Exists(Path.Combine(dir, name)));

    internal static ImportPlan Preview(ImportLocation location, CancellationToken ct)
    {
        ValidateRoots(location);
        var files = new List<ImportFile>();
        var excluded = new List<string>();
        var destinations = new HashSet<string>(Names);
        var target = location.Destination;
        var source = location.Source;

        IEnumerable<string> Children(string relativeDir)
        {
            string path = relativeDir.Length == 0 ? source.FullPath : RootAccess.Child(source, relativeDir);
            using var parent = ImportDirectoryGuard.Pin(path);
            foreach (var item in Directory.EnumerateFileSystemEntries(path))
            {
                ct.ThrowIfCancellationRequested();
                yield return Path.Combine(relativeDir, Path.GetFileName(item));
            }
        }

        void Add(ImportGroup group, string relative, string unit, string? conflict = null)
        {
            string path = RootAccess.Child(source, relative);
            var info = new FileInfo(path);
            CheckPath(path);
            if (!destinations.Add(relative)) throw new IOException("多个来源对应同一目标：" + relative);
            conflict ??= FindConflict(target, relative);
            bool directory = Attributes(path).HasFlag(FileAttributes.Directory);
            files.Add(new(group, relative, unit, directory ? 0 : info.Length,
                directory ? 0 : info.LastWriteTimeUtc.Ticks, conflict, directory));
        }

        // Never follow an entry from a recursive enumeration. Each directory is checked before descending.
        IEnumerable<string> TreeFiles(string relative, ImportCategory category)
        {
            var pending = new Stack<string>();
            pending.Push(relative);
            while (pending.TryPop(out var dir))
            {
                bool empty = true;
                foreach (var child in Children(dir))
                {
                    empty = false;
                    var name = Path.GetFileName(child);
                    if (category != ImportCategory.World && (IsPrivate(name) || (Personal.TryGetValue(name, out var nested) && nested != category)))
                    {
                        excluded.Add(child);
                        continue;
                    }
                    string path = RootAccess.Child(source, child);
                    if ((Attributes(path) & FileAttributes.Directory) != 0) pending.Push(child);
                    else yield return child;
                }
                if (empty && category == ImportCategory.World) yield return dir;
            }
        }

        void ReadPersonal(string relative, ImportGroup group)
        {
            var path = RootAccess.Child(source, relative);
            if ((Attributes(path) & FileAttributes.Directory) == 0)
            {
                if (Path.HasExtension(relative)) Add(group, relative, relative);
                else excluded.Add(relative);
                return;
            }
            if (Path.HasExtension(Path.GetFileName(relative))) { excluded.Add(relative); return; }
            foreach (var item in Children(relative))
            {
                var name = Path.GetFileName(item);
                if (group.Category != ImportCategory.World && (IsPrivate(name) || (Personal.TryGetValue(name, out var nested) && nested != group.Category)))
                {
                    excluded.Add(item);
                    continue;
                }
                bool dir = (Attributes(RootAccess.Child(source, item)) & FileAttributes.Directory) != 0;
                if (group.Category == ImportCategory.World && !dir) { excluded.Add(item); continue; }
                // A world and a directory pack are indivisible in the presence of an existing destination.
                bool wholeDirectory = dir && group.Category is ImportCategory.World or ImportCategory.ResourcePack or ImportCategory.ShaderPack;
                var conflict = wholeDirectory ? FindConflict(target, item) : null;
                foreach (var leaf in dir ? TreeFiles(item, group.Category) : [item])
                {
                    var extension = Path.GetExtension(leaf);
                    if (group.Category is ImportCategory.Screenshot or ImportCategory.Character &&
                        !new[] { ".png", ".jpg", ".jpeg", ".webp" }.Contains(extension, Names)) { excluded.Add(leaf); continue; }
                    Add(group, leaf, wholeDirectory ? item : leaf, conflict);
                }
            }
        }

        void ReadVersion(string scope)
        {
            var id = Path.GetFileName(scope);
            var definition = Path.Combine(scope, id + ".json");
            var jar = Path.Combine(scope, id + ".jar");
            bool hasDefinition = !IsPrivate(id + ".json") && File.Exists(RootAccess.Child(source, definition));
            var conflict = FindConflict(target, definition) ?? FindConflict(target, jar);
            foreach (var relative in Children(scope))
            {
                var name = Path.GetFileName(relative);
                if (IsPrivate(name)) excluded.Add(relative);
                else if (Personal.TryGetValue(name, out var category)) ReadPersonal(relative, new(scope, category));
                else if (hasDefinition && (Names.Equals(relative, definition) || Names.Equals(relative, jar)))
                    Add(new(scope, ImportCategory.Version), relative, definition, conflict);
                else excluded.Add(relative);
            }
        }

        void ReadDependencies(string root)
        {
            var group = new ImportGroup("", ImportCategory.Dependencies);
            foreach (var relative in TreeFiles(root, group.Category))
            {
                var segments = relative.Split(Path.DirectorySeparatorChar);
                var name = segments[^1];
                bool allowed = Names.Equals(segments[0], "libraries")
                    ? segments.Length >= 5 && name.StartsWith(segments[^3] + "-" + segments[^2], StringComparison.OrdinalIgnoreCase) && name.EndsWith(".jar", StringComparison.OrdinalIgnoreCase)
                    : segments.Length == 3 && Names.Equals(segments[1], "indexes") && name.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
                        || segments.Length == 4 && Names.Equals(segments[1], "objects") && name.Length == 40 && name.All(Uri.IsHexDigit) && Names.Equals(segments[2], name[..2]);
                if (allowed) Add(group, relative, relative);
                else excluded.Add(relative);
            }
        }

        ct.ThrowIfCancellationRequested();
        foreach (var relative in Children(""))
        {
            if (Personal.TryGetValue(relative, out var category)) ReadPersonal(relative, new("", category));
            else if (Names.Equals(relative, "versions"))
            {
                foreach (var scope in Children(relative))
                {
                    if ((Attributes(RootAccess.Child(source, scope)) & FileAttributes.Directory) != 0) ReadVersion(scope);
                    else excluded.Add(scope);
                }
            }
            else if (Names.Equals(relative, "libraries")) ReadDependencies(relative);
            else if (Names.Equals(relative, "assets"))
            {
                foreach (var child in Children(relative))
                {
                    if (Path.GetFileName(child).ToLowerInvariant() is "indexes" or "objects") ReadDependencies(child);
                    else excluded.Add(child);
                }
            }
            else excluded.Add(relative);
        }
        return new(location, files.AsReadOnly(), excluded.AsReadOnly(), ImportDirectoryGuard.AvailableSpace(target.FullPath));
    }

    internal static bool IsPrivate(string name)
    {
        string lower = name.ToLowerInvariant();
        return lower.StartsWith("launcher_", StringComparison.Ordinal) || lower.Contains("account", StringComparison.Ordinal) ||
            lower.Contains("credential", StringComparison.Ordinal) || lower.Contains("token", StringComparison.Ordinal) ||
            lower is "pcl" or ".hmcl" or "hmcl.json" or "hmclversion.cfg" or "modpack.cfg" or "authlib-injector" or "session.lock";
    }

    private static FileAttributes Attributes(string path)
    {
        var attributes = File.GetAttributes(path);
        if ((attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("路径包含重解析点：" + path);
        return attributes;
    }

    private static void CheckPath(string path)
    {
        for (string? p = path; p != null; p = Path.GetDirectoryName(p)) Attributes(p);
    }

    private static string? FindConflict(RootRef root, string relative)
    {
        string path = RootAccess.Child(root, relative);
        for (string? p = path; p != null && !Names.Equals(p, root.FullPath); p = Path.GetDirectoryName(p))
        {
            try
            {
                var attributes = Attributes(p);
                CheckPath(p);
                if (Names.Equals(p, path) || (attributes & FileAttributes.Directory) == 0) return p;
                break;
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
        return null;
    }

    private static void ValidateRoots(ImportLocation location)
    {
        using var source = ImportDirectoryGuard.Pin(location.Source.FullPath);
        using var target = ImportDirectoryGuard.Pin(location.Destination.FullPath);
        string from = source.PhysicalPath(), to = target.PhysicalPath();
        if (location.Source.RootId == location.Destination.RootId || Names.Equals(from, to) ||
            from.StartsWith(to + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
            to.StartsWith(from + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new IOException($"来源和目标目录重叠：{location.Source.FullPath} / {location.Destination.FullPath}");
        foreach (var root in new[] { location.Source, location.Destination })
        {
            var actual = RootAccess.Inspect(root.FullPath);
            if (actual.RootId != root.RootId || !Equals(actual.PhysicalKey, root.PhysicalKey))
                throw new IOException("物理目录已变化，请重新预览：" + root.FullPath);
        }
    }
}
