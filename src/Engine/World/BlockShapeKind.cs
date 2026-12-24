namespace Engine.World;

/// <summary>Форма блока в нормализованном локальном пространстве прототипа.</summary>
public enum BlockShapeKind
{
    /// <summary>Полный прямоугольный параллелепипед — legacy/default форма.</summary>
    Box,

    /// <summary>Треугольная призма (клиновидный блок), вытянутая вдоль локальной оси Z.</summary>
    Wedge,

    /// <summary>Угловой тетраэдральный клин, занимающий одну вершину габаритного куба.</summary>
    CornerWedge,

    /// <summary>Прямоугольный блок со срезанными углами (beveled/chamfered box).</summary>
    BeveledBox,

    /// <summary>Зеркальная относительно локальной оси X версия клиновидной призмы.</summary>
    MirroredWedge,

    /// <summary>Зеркальная относительно локальной оси X версия углового клина.</summary>
    MirroredCornerWedge
}
