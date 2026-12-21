namespace Starforge.Client;

/// <summary>
/// Стек открытых игровых панелей. Escape закрывает последнюю открытую панель,
/// а не завершает процесс клиента. Новые окна (инвентарь, карта, настройки) используют тот же стек.
/// </summary>
public sealed class GameUiPanelStack
{
    private readonly List<(string Id, Action Close)> _openPanels = [];

    public int Count => _openPanels.Count;

    public void Open(string id, Action close)
    {
        if (string.IsNullOrWhiteSpace(id))
            throw new ArgumentException("Идентификатор панели не может быть пустым.", nameof(id));
        ArgumentNullException.ThrowIfNull(close);

        int existing = _openPanels.FindIndex(panel => string.Equals(panel.Id, id, StringComparison.Ordinal));
        if (existing >= 0)
            _openPanels.RemoveAt(existing);

        _openPanels.Add((id, close));
    }

    public bool Remove(string id)
    {
        int index = _openPanels.FindIndex(panel => string.Equals(panel.Id, id, StringComparison.Ordinal));
        if (index < 0)
            return false;

        _openPanels.RemoveAt(index);
        return true;
    }

    public bool TryCloseTopmost()
    {
        if (_openPanels.Count == 0)
            return false;

        int top = _openPanels.Count - 1;
        Action close = _openPanels[top].Close;
        _openPanels.RemoveAt(top);
        close();
        return true;
    }

    public bool IsOpen(string id) =>
        _openPanels.Any(panel => string.Equals(panel.Id, id, StringComparison.Ordinal));
}
