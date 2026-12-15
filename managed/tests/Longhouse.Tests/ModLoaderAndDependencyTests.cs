using Longhouse.Core;
using Xunit;

namespace Longhouse.Tests;

public class ModLoaderAndDependencyTests
{
    private static ModManifest MakeManifest(string id, int priority = 0, params (string depId, bool optional)[] deps)
        => new()
        {
            Id = id,
            Name = id,
            Version = "1.0.0",
            EntryAssembly = $"{id}.dll",
            EntryType = $"{id}.Entry",
            LoadPriority = priority,
            Dependencies = deps.Select(d => new ModDependency { Id = d.depId, Optional = d.optional }).ToList()
        };

    [Fact]
    public void TopologicalSort_OrdersDependenciesBeforeDependents()
    {
        var modC = MakeManifest("mod.c", 0, ("mod.b", false));
        var modB = MakeManifest("mod.b", 0, ("mod.a", false));
        var modA = MakeManifest("mod.a", 0);

        var ordered = ModDependencyResolver.ResolveLoadOrder(new[] { modC, modB, modA });

        Assert.Equal(new[] { "mod.a", "mod.b", "mod.c" }, ordered.Select(m => m.Id));
    }

    [Fact]
    public void TopologicalSort_RespectsLoadPriorityOnTies()
    {
        var low = MakeManifest("mod.low", priority: 1);
        var high = MakeManifest("mod.high", priority: 100);

        var ordered = ModDependencyResolver.ResolveLoadOrder(new[] { low, high });

        Assert.Equal(new[] { "mod.high", "mod.low" }, ordered.Select(m => m.Id));
    }

    [Fact]
    public void TopologicalSort_ThrowsOnCycle()
    {
        var a = MakeManifest("mod.a", 0, ("mod.b", false));
        var b = MakeManifest("mod.b", 0, ("mod.a", false));

        var ex = Assert.Throws<DependencyResolutionException>(
            () => ModDependencyResolver.ResolveLoadOrder(new[] { a, b }));
        Assert.Contains("Circular dependency", ex.Message);
    }

    [Fact]
    public void TopologicalSort_ThrowsOnMissingRequiredDependency_ButAllowsOptional()
    {
        var missingReq = MakeManifest("mod.req", 0, ("mod.missing", false));
        Assert.Throws<DependencyResolutionException>(
            () => ModDependencyResolver.ResolveLoadOrder(new[] { missingReq }));

        var optionalOnly = MakeManifest("mod.opt", 0, ("mod.missing", true));
        var ordered = ModDependencyResolver.ResolveLoadOrder(new[] { optionalOnly });
        Assert.Single(ordered);
    }

    [Fact]
    public void TopologicalSort_EnforcesSemVerVersionRange()
    {
        var lib = MakeManifest("mod.lib");
        lib.Version = "1.2.0";

        var okDep = MakeManifest("mod.ok");
        okDep.Dependencies.Add(new ModDependency { Id = "mod.lib", VersionRange = "^1.0.0" });
        Assert.Equal(2, ModDependencyResolver.ResolveLoadOrder(new[] { lib, okDep }).Count);

        var badDep = MakeManifest("mod.bad");
        badDep.Dependencies.Add(new ModDependency { Id = "mod.lib", VersionRange = ">=2.0.0" });
        Assert.Throws<DependencyResolutionException>(
            () => ModDependencyResolver.ResolveLoadOrder(new[] { lib, badDep }));
    }

    [Fact]
    public void DiscoverManifests_ReadsSampleModJson()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "longhouse_test_" + Guid.NewGuid().ToString("N"));
        string modDir = Path.Combine(tempRoot, "Mods", "Longhouse.SampleMod");
        Directory.CreateDirectory(modDir);

        try
        {
            string sampleJson = Path.Combine(AppContext.BaseDirectory, "mod.json");
            Assert.True(File.Exists(sampleJson), $"Expected mod.json at '{sampleJson}'");
            File.Copy(sampleJson, Path.Combine(modDir, "mod.json"));

            var manifests = ModLoader.DiscoverManifests(Path.Combine(tempRoot, "Mods"));
            var manifest = Assert.Single(manifests);
            Assert.Equal("longhouse.sample-mod", manifest.Id);
            Assert.Equal("Longhouse.SampleMod.dll", manifest.EntryAssembly);
            Assert.Equal("Longhouse.SampleMod.SampleModEntry", manifest.EntryType);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                try { Directory.Delete(tempRoot, recursive: true); } catch { /* Non-collectible ALC keeps DLL locked on Windows */ }
            }
        }
    }

    [Fact]
    public void JsonConfigService_CreatesAndReloadsConfig()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "longhouse_cfg_" + Guid.NewGuid().ToString("N"));
        try
        {
            var svc = new JsonConfigService(tempDir);
            var cfg = svc.Load<SampleMod.SampleModConfig>();
            Assert.True(cfg.EnableSeasonGreeting);

            cfg.StaminaMultiplier = 2.5f;
            svc.Save(cfg);

            var reloaded = svc.Load<SampleMod.SampleModConfig>();
            Assert.Equal(2.5f, reloaded.StaminaMultiplier);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void ModLoader_LoadsSampleMod_FromIsolatedAssemblyLoadContext()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "longhouse_load_" + Guid.NewGuid().ToString("N"));
        string modDir = Path.Combine(tempRoot, "Mods", "Longhouse.SampleMod");
        Directory.CreateDirectory(modDir);

        try
        {
            File.Copy(Path.Combine(AppContext.BaseDirectory, "mod.json"), Path.Combine(modDir, "mod.json"));
            File.Copy(
                Path.Combine(AppContext.BaseDirectory, "Longhouse.SampleMod.dll"),
                Path.Combine(modDir, "Longhouse.SampleMod.dll"));

            var loader = new ModLoader();
            var loaded = loader.LoadAll(tempRoot);

            var mod = Assert.Single(loaded);
            Assert.Equal("longhouse.sample-mod", mod.Manifest.Id);
            Assert.Equal("Longhouse.SampleMod.SampleModEntry", mod.Instance.GetType().FullName);

            loader.UnloadAll();
            Assert.Empty(loader.LoadedMods);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                try { Directory.Delete(tempRoot, recursive: true); } catch { /* Non-collectible ALC keeps DLL locked on Windows */ }
            }
        }
    }

    [Fact]
    public void ModLoader_LoadAll_IsFaultTolerantAndRecordsDiagnostics()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "longhouse_diag_" + Guid.NewGuid().ToString("N"));
        string goodDir = Path.Combine(tempRoot, "Mods", "Longhouse.SampleMod");
        string brokenDir = Path.Combine(tempRoot, "Mods", "BrokenMod");
        Directory.CreateDirectory(goodDir);
        Directory.CreateDirectory(brokenDir);

        try
        {
            File.Copy(Path.Combine(AppContext.BaseDirectory, "mod.json"), Path.Combine(goodDir, "mod.json"));
            File.Copy(
                Path.Combine(AppContext.BaseDirectory, "Longhouse.SampleMod.dll"),
                Path.Combine(goodDir, "Longhouse.SampleMod.dll"));

            File.WriteAllText(Path.Combine(brokenDir, "mod.json"), """
                {
                  "id": "mod.broken",
                  "name": "Broken Mod",
                  "version": "1.0.0",
                  "dependencies": [ { "id": "mod.nonexistent", "optional": false } ],
                  "entryAssembly": "Broken.dll",
                  "entryType": "Broken.Entry"
                }
                """);

            var loader = new ModLoader();
            var loaded = loader.LoadAll(tempRoot);

            var good = Assert.Single(loaded);
            Assert.Equal("longhouse.sample-mod", good.Manifest.Id);

            Assert.Equal(2, loader.Diagnostics.Count);
            Assert.Contains(loader.Diagnostics, d => d.ModId == "longhouse.sample-mod" && d.Status == ModLoadStatus.Loaded);
            Assert.Contains(loader.Diagnostics, d => d.ModId == "mod.broken" && d.Status == ModLoadStatus.MissingDependency);

            loader.UnloadAll();
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                try { Directory.Delete(tempRoot, recursive: true); } catch { }
            }
        }
    }

    public sealed class ThrowingInitMod : ModBase
    {
        public override void OnInitialize() => throw new InvalidOperationException("init failed");
    }

    public sealed class OrderTrackingDepMod : ModBase
    {
        public override void OnInitialize()
        {
            if (Context.Services.GetService(typeof(List<string>)) is List<string> order)
                order.Add("mod.dep");
        }
    }

    public sealed class OrderTrackingChildMod : ModBase
    {
        public override void OnInitialize()
        {
            if (Context.Services.GetService(typeof(List<string>)) is List<string> order)
                order.Add("mod.child");
        }
    }

    [Fact]
    public void ModLoader_InitializesDependenciesBeforeDependents()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "longhouse_initorder_" + Guid.NewGuid().ToString("N"));
        string depDir = Path.Combine(tempRoot, "Mods", "ModDep");
        string childDir = Path.Combine(tempRoot, "Mods", "ModChild");
        Directory.CreateDirectory(depDir);
        Directory.CreateDirectory(childDir);

        try
        {
            string testsDll = typeof(ModLoaderAndDependencyTests).Assembly.Location;
            File.Copy(testsDll, Path.Combine(depDir, "Longhouse.Tests.dll"));
            File.Copy(testsDll, Path.Combine(childDir, "Longhouse.Tests.dll"));

            File.WriteAllText(Path.Combine(depDir, "mod.json"), $$"""
                {
                  "id": "mod.dep",
                  "name": "Dep Mod",
                  "version": "1.0.0",
                  "entryAssembly": "Longhouse.Tests.dll",
                  "entryType": "{{typeof(OrderTrackingDepMod).FullName}}"
                }
                """);

            File.WriteAllText(Path.Combine(childDir, "mod.json"), $$"""
                {
                  "id": "mod.child",
                  "name": "Child Mod",
                  "version": "1.0.0",
                  "dependencies": [ { "id": "mod.dep", "optional": false } ],
                  "entryAssembly": "Longhouse.Tests.dll",
                  "entryType": "{{typeof(OrderTrackingChildMod).FullName}}"
                }
                """);

            var initOrder = new List<string>();
            var services = new SimpleServiceProvider();
            services.Register(initOrder);
            var loader = new ModLoader(services: services);
            loader.LoadAll(tempRoot);

            Assert.Equal(new[] { "mod.dep", "mod.child" }, initOrder);
            loader.UnloadAll();
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                try { Directory.Delete(tempRoot, recursive: true); } catch { }
            }
        }
    }

    [Fact]
    public void ModLoader_RecordsIncompatibleVersion_AndRemovesModOnInitializeFailure()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "longhouse_initfail_" + Guid.NewGuid().ToString("N"));
        string depDir = Path.Combine(tempRoot, "Mods", "ModA");
        string badVerDir = Path.Combine(tempRoot, "Mods", "ModB");
        string throwDir = Path.Combine(tempRoot, "Mods", "ModC");
        Directory.CreateDirectory(depDir);
        Directory.CreateDirectory(badVerDir);
        Directory.CreateDirectory(throwDir);

        try
        {
            File.Copy(Path.Combine(AppContext.BaseDirectory, "mod.json"), Path.Combine(depDir, "mod.json"));
            File.Copy(
                Path.Combine(AppContext.BaseDirectory, "Longhouse.SampleMod.dll"),
                Path.Combine(depDir, "Longhouse.SampleMod.dll"));

            File.WriteAllText(Path.Combine(badVerDir, "mod.json"), """
                {
                  "id": "mod.badver",
                  "name": "Bad Version Mod",
                  "version": "1.0.0",
                  "dependencies": [ { "id": "longhouse.sample-mod", "versionRange": ">=9.0.0", "optional": false } ],
                  "entryAssembly": "Missing.dll",
                  "entryType": "Missing.Entry"
                }
                """);

            string testsDll = typeof(ModLoaderAndDependencyTests).Assembly.Location;
            File.Copy(testsDll, Path.Combine(throwDir, "Longhouse.Tests.dll"));
            File.WriteAllText(Path.Combine(throwDir, "mod.json"), $$"""
                {
                  "id": "mod.throwinit",
                  "name": "Throwing Init Mod",
                  "version": "1.0.0",
                  "entryAssembly": "Longhouse.Tests.dll",
                  "entryType": "{{typeof(ThrowingInitMod).FullName}}"
                }
                """);

            var loader = new ModLoader();
            var loaded = loader.LoadAll(tempRoot);

            // Only SampleMod remains loaded; ThrowingInitMod was removed on OnInitialize failure
            var healthy = Assert.Single(loaded);
            Assert.Equal("longhouse.sample-mod", healthy.Manifest.Id);

            Assert.Contains(loader.Diagnostics, d => d.ModId == "mod.badver" && d.Status == ModLoadStatus.IncompatibleVersion);
            Assert.Contains(loader.Diagnostics, d => d.ModId == "mod.throwinit" && d.Status == ModLoadStatus.Failed);

            loader.UnloadAll();
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                try { Directory.Delete(tempRoot, recursive: true); } catch { }
            }
        }
    }
}
