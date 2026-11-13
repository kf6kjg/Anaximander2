using System;
using System.Reflection;
using DataReader;
using LibreMetaverse;
using NUnit.Framework;

namespace UnitTests {
    // Construct persisted prim state without a database. Brief 05 tests row loading.
    [TestFixture]
    public class PrimTransformTests {
        private static Prim Create(Vector3? groupPosition, Vector3? position = null,
                Quaternion? rotation = null, Quaternion? rootRotation = null) {
            var prim = (Prim)Activator.CreateInstance(typeof(Prim), nonPublic: true);
            typeof(Prim).GetProperty(nameof(Prim.GroupPosition)).SetValue(prim, groupPosition);
            typeof(Prim).GetProperty(nameof(Prim.Position)).SetValue(prim, position);
            typeof(Prim).GetProperty(nameof(Prim.Rotation)).SetValue(prim, rotation);
            typeof(Prim).GetProperty(nameof(Prim.RootRotation)).SetValue(prim, rootRotation);
            return prim;
        }

        private static void Offset(Prim prim, Vector2 offset) {
            typeof(Prim).GetMethod("Offset", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(prim, new object[] { offset });
        }

        [Test]
        public void NeighborOffsetPreservesHeightAndLocalPosition() {
            var prim = Create(new Vector3(100, 120, 30), new Vector3(8, 2, 4));
            Offset(prim, new Vector2(-256, 512));
            Assert.That(prim.GroupPosition, Is.EqualTo(new Vector3(-156, 632, 30)));
            Assert.That(prim.Position, Is.EqualTo(new Vector3(8, 2, 4)));
            Assert.That(prim.ComputeWorldPosition(), Is.EqualTo(new Vector3(-156, 632, 30)));
        }

        [Test]
        public void OffsetDoesNotInventMissingGroupPosition() {
            var prim = Create(null);
            Offset(prim, new Vector2(256, -256));
            Assert.That(prim.GroupPosition, Is.Null);
            Assert.That(prim.ComputeWorldPosition(), Is.Null);
        }

        [Test]
        public void LinkedRotationAndTranslationMatchIndependentBaseline() {
            // tests/fixtures/baseline/linked-prim.json: 90-degree root, 45-degree child.
            float rootAngle = (float)(Math.PI / 4);
            float childAngle = (float)(Math.PI / 8);
            var prim = Create(new Vector3(100, 120, 30), new Vector3(8, 2, 4),
                new Quaternion(0, 0, (float)Math.Sin(childAngle), (float)Math.Cos(childAngle)),
                new Quaternion(0, 0, (float)Math.Sin(rootAngle), (float)Math.Cos(rootAngle)));
            var position = prim.ComputeWorldPosition().Value;
            var rotation = prim.ComputeWorldRotation().Value;
            Assert.That(position.X, Is.EqualTo(98).Within(0.0001));
            Assert.That(position.Y, Is.EqualTo(128).Within(0.0001));
            Assert.That(position.Z, Is.EqualTo(34).Within(0.0001));
            Assert.That(rotation.X, Is.EqualTo(0).Within(0.0001));
            Assert.That(rotation.Y, Is.EqualTo(0).Within(0.0001));
            Assert.That(rotation.Z, Is.EqualTo(0.9238795325).Within(0.0001));
            Assert.That(rotation.W, Is.EqualTo(0.3826834324).Within(0.0001));
        }

        [Test]
        public void MissingChildTransformDoesNotBecomeOrigin() {
            var prim = Create(new Vector3(100, 120, 30), rootRotation: Quaternion.Identity);
            Assert.That(prim.ComputeWorldPosition(), Is.Null);
            Assert.That(prim.ComputeWorldRotation(), Is.Null);
        }
    }
}
