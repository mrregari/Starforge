using Engine.Structures;

namespace Engine.Ships;

/// <summary>
/// Корабль это блочная структура. Всё, что нужно для стройки, повреждений и свойств блоков, лежит в
/// <see cref="BlockStructure"/>; сюда позже придёт то, что есть только у кораблей (тяга двигателей, управление, экипаж).
/// </summary>
public sealed class Ship(string name, int sizeX, int sizeY, int sizeZ, BlockRegistry registry, string? coreBlockId = null)
    : BlockStructure(name, sizeX, sizeY, sizeZ, registry, coreBlockId);
