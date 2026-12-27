using System.Numerics;
using Engine.Common.Physics;
using Xunit;

namespace Tests.Common.Physics;

/// <summary>
/// Whatever way a box lies in the ground, there is a contact. Almost upright ones once lost it: the box's edges and
/// those at the ground's far corners were nearly parallel, and crossing them gave a gap that wasn't there.
/// </summary>
public sealed class RestingContactTests(ITestOutputHelper output)
{
    [Fact]
    public void A_box_in_the_ground_touches_it_however_little_it_leans()
    {
        var narrowphase = new Narrowphase();
        // Two triangles of 160 m, as a cooked level's ground is.
        var ground = new TriangleMeshShape([new(-80, 0, -80), new(80, 0, -80), new(80, 0, 80), new(-80, 0, 80)], [0, 2, 1, 0, 3, 2]);
        var box = ConvexHull.Box(new Vector3(0.5f));
        var random = new Random(1);
        var contacts = new List<ShapeContact>();
        var missed = new SortedDictionary<i32, i32>();
        const i32 tries = 200_000;
        for (var i = 0; i < tries; i++)
        {
            var power = random.Next(-8, 0);
            var lean = MathF.Pow(10, power + random.NextSingle());
            var about = random.NextSingle() * MathF.Tau;
            var turned = Quaternion.CreateFromAxisAngle(Vector3.UnitY, random.NextSingle() * MathF.Tau) *
                         Quaternion.CreateFromAxisAngle(new Vector3(MathF.Cos(about), 0, MathF.Sin(about)), lean);
            var at = new Vector3(random.NextSingle() * 150 - 75, 0.5f - random.NextSingle() * 0.1f, random.NextSingle() * 150 - 75);
            contacts.Clear();
            narrowphase.CollideAll(box, new RigidTransform(at, Quaternion.Normalize(turned)), ground, RigidTransform.Identity, 0.02f, contacts);
            if (!contacts.Exists(contact => contact.Manifold.Count > 0 && contact.Manifold.Normal.Y < -0.99f))
                missed[power] = missed.GetValueOrDefault(power) + 1;
        }

        output.WriteLine($"{missed.Values.Sum()} of {tries} have no contact; by lean: {string.Join(", ", missed.Select(m => $"1e{m.Key} rad: {m.Value}"))}");
        Assert.Empty(missed);
    }
}
