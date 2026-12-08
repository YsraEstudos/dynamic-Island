namespace SysGuard.Connect;

/// <summary>Botão do mouse que o Connect pode injetar.</summary>
internal enum InjectButton
{
    Left = 0,
    Right = 1,
    Middle = 2,
    X1 = 3,
    X2 = 4,
}

/// <summary>Um evento de liberação (tecla ou botão).</summary>
internal readonly record struct InputRelease(bool IsKey, int ScanCode, bool Extended, InjectButton Button);

/// <summary>
/// Registro do que a sessão injetou no PC de destino: teclas e botões que estão pressionados por nós.
/// É a única fonte para <c>RELEASE_ALL</c> — liberar teclas físicas do usuário seria pior que deixar
/// uma tecla presa.
/// </summary>
internal sealed class InjectedInputState
{
    private readonly HashSet<int> _keys = [];
    private readonly HashSet<InjectButton> _buttons = [];

    public int KeyCount => _keys.Count;

    public int ButtonCount => _buttons.Count;

    public bool IsEmpty => _keys.Count == 0 && _buttons.Count == 0;

    public void KeyDown(int scanCode, bool extended) => _keys.Add(PackKey(scanCode, extended));

    public void KeyUp(int scanCode, bool extended) => _keys.Remove(PackKey(scanCode, extended));

    public void ButtonDown(InjectButton button) => _buttons.Add(button);

    public void ButtonUp(InjectButton button) => _buttons.Remove(button);

    /// <summary>
    /// Eventos para soltar tudo o que foi injetado, em ordem estável (teclas, depois botões). Não
    /// altera o estado; use <see cref="TakeReleaseAll"/> para liberar e limpar de uma vez.
    /// </summary>
    public IReadOnlyList<InputRelease> BuildReleaseAll()
    {
        var releases = new List<InputRelease>(_keys.Count + _buttons.Count);

        foreach (int packed in _keys.OrderBy(value => value))
        {
            int scanCode = packed & 0xFF;
            bool extended = (packed & 0x100) != 0;
            releases.Add(new InputRelease(true, scanCode, extended, InjectButton.Left));
        }

        foreach (var button in _buttons.OrderBy(value => (int)value))
        {
            releases.Add(new InputRelease(false, 0, false, button));
        }

        return releases;
    }

    /// <summary>Copia para liberar e limpa o registro (depois disso nada fica pendente).</summary>
    public IReadOnlyList<InputRelease> TakeReleaseAll()
    {
        var releases = BuildReleaseAll();
        Clear();
        return releases;
    }

    public void Clear()
    {
        _keys.Clear();
        _buttons.Clear();
    }

    private static int PackKey(int scanCode, bool extended) => (scanCode & 0xFF) | (extended ? 0x100 : 0);
}
