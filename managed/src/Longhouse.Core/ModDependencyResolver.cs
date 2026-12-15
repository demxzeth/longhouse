namespace Longhouse.Core;

public sealed class DependencyResolutionException : Exception
{
    public DependencyResolutionException(string message) : base(message) { }
}

/// <summary>
/// Resolves mod load order using topological sort (Kahn's algorithm) with cycle and missing-dependency detection.
/// </summary>
public static class ModDependencyResolver
{
    public static IReadOnlyList<ModManifest> ResolveLoadOrder(IEnumerable<ModManifest> manifests)
    {
        var list = manifests.ToList();
        var byId = new Dictionary<string, ModManifest>(StringComparer.OrdinalIgnoreCase);

        foreach (var manifest in list)
        {
            manifest.Validate();
            if (!byId.TryAdd(manifest.Id, manifest))
            {
                throw new DependencyResolutionException($"Duplicate mod ID detected: '{manifest.Id}'.");
            }
        }

        // Build adjacency list: dependency -> dependents
        var inDegree = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var dependents = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

        foreach (var mod in list)
        {
            inDegree[mod.Id] = 0;
            dependents[mod.Id] = new List<string>();
        }

        foreach (var mod in list)
        {
            var seenDeps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var dep in mod.Dependencies)
            {
                if (string.IsNullOrWhiteSpace(dep.Id))
                {
                    throw new DependencyResolutionException($"Mod '{mod.Id}' has a dependency with an empty id.");
                }

                if (string.Equals(dep.Id, mod.Id, StringComparison.OrdinalIgnoreCase))
                {
                    throw new DependencyResolutionException($"Mod '{mod.Id}' cannot depend on itself.");
                }

                if (!byId.TryGetValue(dep.Id, out var targetDep))
                {
                    if (dep.Optional)
                    {
                        continue;
                    }

                    throw new DependencyResolutionException(
                        $"Mod '{mod.Id}' requires missing dependency '{dep.Id}'.");
                }

                if (!string.IsNullOrWhiteSpace(dep.VersionRange) &&
                    !SatisfiesVersionRange(targetDep.Version, dep.VersionRange))
                {
                    throw new DependencyResolutionException(
                        $"Mod '{mod.Id}' requires '{dep.Id}' matching '{dep.VersionRange}', but found '{targetDep.Version}'.");
                }

                if (seenDeps.Add(dep.Id))
                {
                    dependents[dep.Id].Add(mod.Id);
                    inDegree[mod.Id]++;
                }
            }
        }

        // Deterministic priority queue ordered by LoadPriority descending, then Id ascending
        var ready = new List<ModManifest>();
        foreach (var (id, deg) in inDegree)
        {
            if (deg == 0)
            {
                ready.Add(byId[id]);
            }
        }

        var ordered = new List<ModManifest>(list.Count);
        while (ready.Count > 0)
        {
            ready.Sort((a, b) =>
            {
                int cmp = b.LoadPriority.CompareTo(a.LoadPriority);
                return cmp != 0 ? cmp : string.Compare(a.Id, b.Id, StringComparison.OrdinalIgnoreCase);
            });

            var current = ready[0];
            ready.RemoveAt(0);
            ordered.Add(current);

            foreach (var depId in dependents[current.Id])
            {
                inDegree[depId]--;
                if (inDegree[depId] == 0)
                {
                    ready.Add(byId[depId]);
                }
            }
        }

        if (ordered.Count != list.Count)
        {
            var cycleNodes = inDegree.Where(kv => kv.Value > 0).Select(kv => kv.Key);
            throw new DependencyResolutionException(
                $"Circular dependency detected among mods: {string.Join(", ", cycleNodes)}.");
        }

        return ordered;
    }

    public static bool SatisfiesVersionRange(string actualVersion, string versionRange)
    {
        if (string.IsNullOrWhiteSpace(versionRange) || versionRange == "*")
        {
            return true;
        }

        if (!TryParseSemVer(actualVersion, out var actual))
        {
            return false;
        }

        string range = versionRange.Trim();
        if (range.StartsWith(">=", StringComparison.Ordinal))
        {
            return TryParseSemVer(range[2..], out var min) && actual >= min;
        }

        if (range.StartsWith("^", StringComparison.Ordinal))
        {
            if (!TryParseSemVer(range[1..], out var baseVer))
            {
                return false;
            }

            if (actual < baseVer)
            {
                return false;
            }

            if (baseVer.Major > 0)
            {
                return actual.Major == baseVer.Major;
            }

            return actual.Major == 0 && actual.Minor == baseVer.Minor;
        }

        return TryParseSemVer(range, out var exact) && actual == exact;
    }

    private static bool TryParseSemVer(string text, out Version parsed)
    {
        string clean = text.Trim().TrimStart('v', 'V');
        int dash = clean.IndexOf('-');
        if (dash >= 0)
        {
            clean = clean[..dash];
        }

        return Version.TryParse(clean, out parsed!);
    }
}
