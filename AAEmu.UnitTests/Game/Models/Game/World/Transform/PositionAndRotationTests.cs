using System.Numerics;

using AAEmu.Game.Models.Game.World.Transform;

namespace AAEmu.UnitTests.Game.Models.Game.World.Transform;

public sealed class PositionAndRotationTests
{
    [Test]
    [Arguments(0f, 0f, 0f)]
    [Arguments(0f, 0f, 90f)]
    [Arguments(0f, 0f, 180f)]
    [Arguments(0f, 0f, 202.5f)]
    [Arguments(0f, 0f, 270f)]
    [Arguments(0f, 0f, 355f)]
    [Arguments(15f, -20f, 215f)]
    [Arguments(-30f, 40f, 310f)]
    public async Task ToRollPitchYawShorts_PreservesOrientationWhenReconstructedWithNonNegativeW(
        float rollDeg, float pitchDeg, float yawDeg)
    {
        var pose = new PositionAndRotation();
        pose.SetPosition(0f, 0f, 0f, DegreesToRadians(rollDeg), DegreesToRadians(pitchDeg), DegreesToRadians(yawDeg));

        var expected = Quaternion.Normalize(pose.ToQuaternion());
        var (rx, ry, rz) = pose.ToRollPitchYawShorts();

        // Client decodes int16 xyz / 32767 and reconstructs W = +sqrt(max(0, 1 - X^2 - Y^2 - Z^2)).
        var x = rx / (float)short.MaxValue;
        var y = ry / (float)short.MaxValue;
        var z = rz / (float)short.MaxValue;
        var w = MathF.Sqrt(MathF.Max(0f, 1f - (x * x + y * y + z * z)));
        var reconstructed = Quaternion.Normalize(new Quaternion(x, y, z, w));

        // Compare rotated basis vectors so q and -q are equivalent, while a mirrored yaw fails.
        foreach (var basis in new[] { Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ })
        {
            var expectedDir = Vector3.Transform(basis, expected);
            var actualDir = Vector3.Transform(basis, reconstructed);
            await Assert.That(Vector3.Distance(expectedDir, actualDir)).IsLessThan(0.002f);
        }
    }

    [Test]
    public async Task ToRollPitchYawShorts_YawPast180_FlipsNegativeWQuaternion()
    {
        var pose = new PositionAndRotation();
        pose.SetZRotation(DegreesToRadians(202.5f));
        var raw = pose.ToQuaternion();
        await Assert.That(raw.W).IsLessThan(0f);

        var (rx, ry, rz) = PositionAndRotation.ToRollPitchYawShorts(raw);
        await Assert.That(rx).IsEqualTo((short)0);
        await Assert.That(ry).IsEqualTo((short)0);
        // sin(202.5° / 2) = +0.9808 with W = -0.1951 -> canonicalized to Z = -0.9808, W = +0.1951.
        await Assert.That(rz).IsLessThan((short)-30000);
    }

    private static float DegreesToRadians(float degrees) => degrees * (MathF.PI / 180f);
}
