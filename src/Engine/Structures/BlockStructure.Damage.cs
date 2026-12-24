using System.Numerics;
using Engine.World;

namespace Engine.Structures;

public partial class BlockStructure
{
    /// <summary>
    /// Наносит урон пространственному экземпляру в точке локального пространства конструкции.
    /// Legacy-блоки направляются в существующую adaptive-voxel модель; свободные OBB-блоки
    /// пока используют целостность всего экземпляра без несуществующей локальной voxel-сетки.
    /// </summary>
    public DamageOutcome DamageSpatialBlock(long instanceId, Vector3 hitPoint, float amount)
    {
        if (!IsFiniteVector(hitPoint) || !float.IsFinite(amount) || amount <= 0f
            || !_spatialWorld.TryGet(instanceId, out SpatialBlock spatial))
        {
            return DamageOutcome.None;
        }

        BlockDefinition? definition = Registry.Find(spatial.Block.Id);
        if (definition is null || spatial.Block.Health == 0
            || !_spatialWorld.ResolveShape(spatial).ContainsPoint(spatial.Geometry, hitPoint, tolerance: 0.025f))
        {
            return DamageOutcome.None;
        }

        // Старые сеточные блоки имеют отдельный путь с адаптивным делением на фрагменты.
        if (_legacyCellBySpatialId.TryGetValue(instanceId, out int legacyIndex))
        {
            int x = legacyIndex % Grid.SizeX;
            int y = legacyIndex / Grid.SizeX % Grid.SizeY;
            int z = legacyIndex / (Grid.SizeX * Grid.SizeY);
            Vector3 localPoint = spatial.Geometry.ToBlockPoint(hitPoint);
            Vector3 dimensions = spatial.Geometry.Dimensions.Value;
            Vector3 normalizedHitPoint = new(
                localPoint.X / dimensions.X + 0.5f,
                localPoint.Y / dimensions.Y + 0.5f,
                localPoint.Z / dimensions.Z + 0.5f);
            return DamageBlock(x, y, z, normalizedHitPoint, amount);
        }

        if (amount >= spatial.Block.Health)
        {
            if (instanceId == _coreSpatialInstanceId)
            {
                _spatialWorld.TryRemove(instanceId, out SpatialBlock removedCore);
                _coreSpatialInstanceId = 0;
                IsDestroyed = true;
                Recalculate();
                SpatialBlockDestroyed?.Invoke(new SpatialBlockDestroyedInfo(
                    removedCore.InstanceId, removedCore.Block, removedCore.Geometry, WasCore: true));
                RemoveDisconnectedSpatialBlocks();
                return DamageOutcome.Destroyed;
            }

            return TryRemoveSpatialBlock(instanceId)
                ? DamageOutcome.Destroyed
                : DamageOutcome.None;
        }

        ushort remainingHealth = (ushort)Math.Clamp(
            Math.Ceiling(spatial.Block.Health - amount),
            1d,
            ushort.MaxValue);
        if (!_spatialWorld.TrySetBlock(instanceId, spatial.Block.WithHealth(remainingHealth)))
            return DamageOutcome.None;

        Recalculate();
        return DamageOutcome.Damaged;
    }
}
