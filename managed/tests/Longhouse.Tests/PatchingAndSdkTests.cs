using System.Reflection;
using System.Runtime.InteropServices;
using Longhouse.Patching;
using Longhouse.UE5;
using Xunit;

namespace Longhouse.Tests;

public class PatchingAndSdkTests
{
    public sealed class Calculator
    {
        public int Add(int a, int b) => a + b;

        public int Fail() => throw new InvalidOperationException("boom");
    }

    [Fact]
    public void UFunctionHookRegistry_RunsPrefixOriginalAndPostfix_AndSupportsSkipOriginal()
    {
        var registry = new UFunctionHookRegistry();
        var trace = new List<string>();
        const string fn = "Function /Game/Test.Test_C:DoWork";

        using var pre = registry.Register("mod.a", fn, UFunctionHookPhase.Prefix, ctx =>
        {
            trace.Add("prefix");
            ctx.SkipOriginal = true;
        }, priority: 10);

        using var post = registry.Register("mod.a", fn, UFunctionHookPhase.Postfix, ctx =>
        {
            trace.Add("postfix");
        });

        bool ranOriginal = registry.DispatchManaged(fn, 0x1000, 0x2000, 0x3000, () => trace.Add("original"));

        Assert.False(ranOriginal);
        Assert.Equal(new[] { "prefix", "postfix" }, trace);
    }

    [Fact]
    public void ManagedPatchRegistry_PrefixPostfixAndFinalizerWork()
    {
        var registry = new ManagedPatchRegistry();
        var calc = new Calculator();
        var addMethod = typeof(Calculator).GetMethod(nameof(Calculator.Add))!;
        var failMethod = typeof(Calculator).GetMethod(nameof(Calculator.Fail))!;

        registry.RegisterPrefix("mod.test", addMethod, ctx =>
        {
            ctx.Arguments[0] = (int)ctx.Arguments[0]! * 2;
        });
        registry.RegisterPostfix("mod.test", addMethod, ctx =>
        {
            ctx.Result = (int)ctx.Result! + 1;
        });

        int result = (int)registry.Invoke(addMethod, calc, 3, 4)!;
        Assert.Equal(11, result); // (3*2) + 4 + 1 = 11

        registry.RegisterFinalizer("mod.test", failMethod, ctx =>
        {
            Assert.IsType<InvalidOperationException>(ctx.Exception);
            ctx.Exception = null; // swallow
            ctx.Result = -1;
        });

        int recovered = (int)registry.Invoke(failMethod, calc)!;
        Assert.Equal(-1, recovered);

        registry.UnpatchOwner("mod.test");
        Assert.Equal(7, (int)registry.Invoke(addMethod, calc, 3, 4)!);
    }

    [Fact]
    public void SdkDumper_GeneratesValidCSharpSkeleton()
    {
        var desc = new SdkClassDescriptor(
            "ABP_PlayerCharacter_C",
            "ACharacter",
            new[] { new SdkPropertyDescriptor("Stamina", "float", 0x4A8) },
            new[] { new SdkFunctionDescriptor("AddStamina", "Function /Game/Player.ABP_PlayerCharacter_C:AddStamina") });

        string code = SdkDumper.GenerateCSharpSource(desc);

        Assert.Contains("namespace Longhouse.SDK.MedievalDynasty;", code);
        Assert.Contains("public partial class ABP_PlayerCharacter_C : ACharacter", code);
        Assert.Contains("public float Stamina", code);
        Assert.Contains("TryGetProperty<float>(\"Stamina\", out var v)", code);
        Assert.Contains("public void AddStamina(nint @params = 0)", code);
    }

    private sealed class MockPatchBackend : IManagedPatchBackend
    {
        public string Name => "MockBackend";
        public readonly List<MethodBase> Applied = new();
        public readonly List<MethodBase> Removed = new();

        public void ApplyPatch(MethodBase target, MethodInfo? prefix, MethodInfo? postfix, MethodInfo? finalizer)
            => Applied.Add(target);

        public void RemovePatches(MethodBase target)
            => Removed.Add(target);
    }

    public sealed class LiveTarget
    {
        public int Multiply(int x, int y) => x * y;
    }

    [ManagedPatch(typeof(LiveTarget), nameof(LiveTarget.Multiply))]
    private static class LiveTargetPatch
    {
        [ManagedPrefix]
        public static void Prefix(ref int x) => x += 1;

        [ManagedPostfix]
        public static void Postfix(ref int __result) => __result += 100;
    }

    [Fact]
    public void ManagedPatchRegistry_DelegatesApplyAndUnpatchOwnerToBackend()
    {
        var registry = new ManagedPatchRegistry();
        Assert.Null(registry.Backend);

        var mockBackend = new MockPatchBackend();
        registry.SetBackend(mockBackend);
        Assert.Same(mockBackend, registry.Backend);

        registry.PatchAll("mod.backend.test", typeof(LiveTargetPatch).Assembly);
        var expectedMethod = typeof(LiveTarget).GetMethod(nameof(LiveTarget.Multiply))!;
        Assert.Contains(expectedMethod, mockBackend.Applied);

        registry.UnpatchOwner("mod.backend.test");
        Assert.Contains(expectedMethod, mockBackend.Removed);
    }

    [Fact]
    public void SdkDumper_GenerateFromUmgDump_ParsesAndWritesTypedCSharp()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "longhouse_sdkgen_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        try
        {
            string dumpPath = Path.Combine(tempDir, "umg_dump.txt");
            File.WriteAllText(dumpPath, """
                [1234] WidgetBlueprintGeneratedClass /Game/Blueprints/UI/Dialogue/UI_Dialogue.UI_Dialogue_C (0x000001A2B3C4D5E0)
                  FProperty: NPCText (Offset=0x2B0, Size=24)
                  FProperty: IsActive (Offset=0x2D0, Size=1)
                  UFunction: InitDialogue (Flags=0x4000001)
                """);

            string outDir = Path.Combine(tempDir, "out");
            int count = SdkDumper.GenerateFromUmgDump(dumpPath, outDir, "UI_Dialogue");

            Assert.Equal(1, count);
            string generated = File.ReadAllText(Path.Combine(outDir, "UI_Dialogue_C.g.cs"));
            Assert.Contains("namespace Longhouse.SDK.MedievalDynasty;", generated);
            Assert.Contains("public string? NPCText => TryGetStringProperty(\"NPCText\", out var v) ? v : null;", generated);
            Assert.Contains("public bool IsActive", generated);
            Assert.Contains("public void InitDialogue(nint @params = 0)", generated);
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
    public unsafe void UFunctionCall_SetsParamsInvokesAndReadsResults()
    {
        // Simulated UFunction param struct layout (56 bytes):
        //   0x00: int Amount (4B)
        //   0x08: FName ItemId (8B)
        //   0x10: UObject* TargetObj (8B)
        //   0x18: FString Label (16B: wchar_t* Data, int Num, int Max)
        //   0x28: int ReturnValue (4B)
        //   0x30: UObject* OutActor (8B)
        var layout = new Dictionary<string, (int Offset, int Size)>
        {
            ["Amount"] = (0x00, 4),
            ["ItemId"] = (0x08, 8),
            ["TargetObj"] = (0x10, 8),
            ["Label"] = (0x18, 16),
            ["ReturnValue"] = (0x28, 4),
            ["OutActor"] = (0x30, 8)
        };

        int observedAmount = 0;
        ulong observedFName = 0;
        nint observedObj = 0;
        string? observedLabel = null;

        bool Resolver(string name, out int offset, out int size)
        {
            if (layout.TryGetValue(name, out var info))
            {
                offset = info.Offset;
                size = info.Size;
                return true;
            }

            offset = 0;
            size = 0;
            return false;
        }

        void Invoker(nint target, nint fn, nint parmsBuf)
        {
            byte* p = (byte*)parmsBuf;
            observedAmount = *(int*)(p + 0x00);
            observedFName = *(ulong*)(p + 0x08);
            observedObj = *(nint*)(p + 0x10);

            nint strPtr = *(nint*)(p + 0x18);
            int strNum = *(int*)(p + 0x20);
            observedLabel = strPtr != 0 && strNum > 0 ? Marshal.PtrToStringUni(strPtr, strNum - 1) : null;

            // Write return value & out-object
            *(int*)(p + 0x28) = observedAmount * 3;
            *(nint*)(p + 0x30) = (nint)0x12345678;
        }

        using var call = new UFunctionCall(
            target: 0x1000,
            function: 0x2000,
            parmsSize: 0x38,
            returnOffset: 0x28,
            propResolver: Resolver,
            invoker: Invoker);

        Assert.True(call.IsValid);

        call.Set("Amount", 7)
            .SetFName("ItemId", new FName(0x1122334455667788UL))
            .SetObject("TargetObj", new UObject(0x4000))
            .SetString("Label", "Racimir")
            .Invoke();

        Assert.True(call.WasInvoked);
        Assert.Equal(7, observedAmount);
        Assert.Equal(0x1122334455667788UL, observedFName);
        Assert.Equal((nint)0x4000, observedObj);
        Assert.Equal("Racimir", observedLabel);
        Assert.Equal(21, call.GetResult<int>());

        var outActor = call.GetObjectResult("OutActor");
        Assert.NotNull(outActor);
        Assert.Equal((nint)0x12345678, outActor!.Address);
    }

    [Fact]
    public void UFunctionCall_InvalidTargetOrFunction_IsSafeNoOp()
    {
        using var call = UFunctionCall.Create(null, "MissingFn");
        Assert.False(call.IsValid);
        Assert.False(call.Set("X", 1).TryInvoke());
        Assert.Equal(0, call.GetResult<int>());
        Assert.Null(call.GetObjectResult());
    }
}
