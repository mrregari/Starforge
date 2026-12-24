using Engine.World;

namespace Engine.Structures;

/// <summary>Способ поиска блоков для массового выделения в верфи.</summary>
public enum BlockSelectionFilterKind
{
    /// <summary>Совпадение по стабильному PrototypeId.</summary>
    Prototype,
    /// <summary>Совпадение по фактической convex-форме экземпляра.</summary>
    Shape
}

/// <summary>Чистая проверка критериев фильтра выделения, общая для legacy и spatial-блоков.</summary>
public static class BlockSelectionFilter
{
    public static bool Matches(
        string candidatePrototypeId,
        BlockShapeKind candidateShape,
        string selectedPrototypeId,
        BlockShapeKind selectedShape,
        BlockSelectionFilterKind filter)
    {
        if (string.IsNullOrWhiteSpace(candidatePrototypeId)
            || string.IsNullOrWhiteSpace(selectedPrototypeId))
            return false;

        return filter switch
        {
            BlockSelectionFilterKind.Prototype =>
                string.Equals(candidatePrototypeId, selectedPrototypeId, StringComparison.Ordinal),
            BlockSelectionFilterKind.Shape => candidateShape == selectedShape,
            _ => false
        };
    }
}
