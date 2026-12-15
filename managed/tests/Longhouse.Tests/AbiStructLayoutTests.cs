using System.Runtime.InteropServices;
using Longhouse.Interop;
using Xunit;

namespace Longhouse.Tests;

public class AbiStructLayoutTests
{
    [Fact]
    public unsafe void LhHostApi_MatchesNativeWin64SizeAndAlignment()
    {
        // native/include/longhouse/abi.h:
        // static_assert(sizeof(LhHostApi) == 8 + 57 * sizeof(void*));
        int expectedSize = 8 + 57 * nint.Size;
        Assert.Equal(expectedSize, sizeof(LhHostApi));
        Assert.Equal(464, sizeof(LhHostApi));
    }

    [Fact]
    public void AbiConstants_MatchesNativeHeaderVersion()
    {
        Assert.Equal(0x00000100u, AbiConstants.Version);
    }

    [Fact]
    public unsafe void NativeHostBridge_RejectsNullOrMismatchedStructSizeOrVersion()
    {
        NativeHostBridge.Reset();

        Assert.Equal(LhStatus.InvalidArg, NativeHostBridge.Initialize(null));

        var badSize = new LhHostApi { StructSize = 16, AbiVersion = AbiConstants.Version };
        Assert.Equal(LhStatus.InvalidArg, NativeHostBridge.Initialize(&badSize));

        var badVer = new LhHostApi { StructSize = (uint)sizeof(LhHostApi), AbiVersion = 0x99999999u };
        Assert.Equal(LhStatus.InvalidArg, NativeHostBridge.Initialize(&badVer));

        var valid = new LhHostApi { StructSize = (uint)sizeof(LhHostApi), AbiVersion = AbiConstants.Version };
        Assert.Equal(LhStatus.Ok, NativeHostBridge.Initialize(&valid));
        Assert.True(NativeHostBridge.IsInitialized);

        NativeHostBridge.Reset();
        Assert.False(NativeHostBridge.IsInitialized);
    }
}
