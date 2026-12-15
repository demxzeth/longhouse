using System.Runtime.InteropServices;

namespace Longhouse.Game;

/// <summary>
/// 3D world-space position vector in Unreal Engine centimeters (matches UE4.27 FVector layout).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public readonly record struct GameVector3(float X, float Y, float Z)
{
    public static readonly GameVector3 Zero = new(0f, 0f, 0f);

    /// <summary>
    /// Euclidean distance in Unreal Engine units (centimeters).
    /// </summary>
    public float DistanceTo(GameVector3 other)
    {
        float dx = X - other.X;
        float dy = Y - other.Y;
        float dz = Z - other.Z;
        return MathF.Sqrt(dx * dx + dy * dy + dz * dz);
    }

    /// <summary>
    /// Euclidean distance converted to meters (100 UE units = 1 m).
    /// </summary>
    public float DistanceMetersTo(GameVector3 other) => DistanceTo(other) / 100f;
}

/// <summary>
/// Euler rotation in degrees (matches UE4.27 FRotator layout).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public readonly record struct GameRotator(float Pitch, float Yaw, float Roll)
{
    public static readonly GameRotator Zero = new(0f, 0f, 0f);
}
