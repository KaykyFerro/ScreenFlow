using ScreenFlow.Core.Diagnostics;

namespace ScreenFlow.Core.Control;

public enum GrantOutcome
{
    Granted,
    /// <summary>Liberou o mouse e o teclado, mas o controle virtual não: falta o driver de gamepad virtual.</summary>
    GrantedWithoutGamepad,
    /// <summary>A permissão "liberar controle remoto" (cargos do servidor) não deixa.</summary>
    NotAllowed,
}

public sealed record ControlGrantInfo(Guid ViewerId, string Name, RemoteControlScope Scope);

/// <summary>
/// (1.7.5) A seta de uma pessoa que controla o mouse: no lugar de mexer no ponteiro real do host, cada pessoa ganha a sua seta
/// (cor própria e o nome), desenhada por cima da tela. X e Y são a posição na área de trabalho inteira (0 a 65535, como o
/// <c>SendInput</c> com <c>MOUSEEVENTF_VIRTUALDESK</c>).
/// </summary>
public sealed record RemotePointer(Guid ViewerId, string Name, uint Color, ushort X, ushort Y, bool Holding);

/// <summary>
/// O lado de quem transmite do controle remoto (1.6.0): guarda quem está liberado e para quê, passa a entrada pela
/// <see cref="RemoteInputGate"/> e só então executa no Windows. Nada é liberado por padrão e nada vem de quem assiste:
/// só <see cref="Grant"/>, chamado pelo host, liga (mouse e teclado). <see cref="Revoke"/> e <see cref="RevokeAll"/> (tecla de
/// pânico) cortam na hora e soltam tudo que estava pressionado.
/// </summary>
/// <remarks>
/// (1.7.5) O controle de jogo é a exceção: <see cref="EnsureGamepad"/> o deixa sempre ligado para quem assiste (o controle
/// virtual só nasce quando a pessoa mexe no dela). Mouse e teclado continuam só com o "sim" de quem transmite. O mouse não usa o
/// ponteiro de quem transmite: cada pessoa tem uma seta (<see cref="Pointers"/>); o ponteiro real só vai até a seta durante um
/// clique ou uma rolagem e volta para onde estava. Só uma pessoa segura um botão por vez: enquanto isso, os cliques das outras
/// esperam (ficam descartados).
/// </remarks>
/// <remarks>
/// (Segurança) <paramref name="area"/> diz onde o mouse pode andar (a área transmitida, <see cref="RemoteInputArea"/>): o
/// movimento é levado para lá e preso dentro dela; quando ela não existe (janela minimizada, câmera, festa), o movimento
/// é descartado. Sem <paramref name="area"/> (só nos testes), a posição passa como veio.
/// </remarks>
public sealed class RemoteControlHost(IInputInjector injector, IVirtualPadFactory pads, IRemoteControlAuthority? authority = null,
    Func<RemoteInputArea?>? area = null) : IDisposable
{
    private readonly object _gate = new();
    private readonly Dictionary<Guid, Entry> _entries = [];
    private readonly IRemoteControlAuthority _authority = authority ?? new HostOnlyAuthority();
    private Guid? _holder;
    private (ushort X, ushort Y)? _hostCursor;
    private long _pointerVersion;

    /// <summary>Mudou quem está liberado. Chamado fora da thread da interface.</summary>
    public event Action? Changed;

    public bool GamepadDriverAvailable => pads.DriverAvailable;

    /// <summary>Quem está controlando de verdade (mouse ou teclado). Quem só tem o controle de jogo sempre ligado não entra aqui.</summary>
    public IReadOnlyList<ControlGrantInfo> Grants
    {
        get
        {
            lock (_gate)
                return [.. _entries.Where(p => (p.Value.Gate.Scope & (RemoteControlScope.Mouse | RemoteControlScope.Keyboard)) != 0)
                    .Select(p => new ControlGrantInfo(p.Key, p.Value.Name, p.Value.Gate.Scope))];
        }
    }

    /// <summary>Muda toda vez que uma seta anda, aparece ou some (a tela confere isso a cada quadro, sem receber um aviso por movimento).</summary>
    public long PointerVersion => Interlocked.Read(ref _pointerVersion);

    /// <summary>As setas de quem controla o mouse agora (só quem já mexeu o mouse).</summary>
    public IReadOnlyList<RemotePointer> Pointers
    {
        get
        {
            lock (_gate)
                return [.. _entries.Where(p => p.Value.HasPointer && p.Value.Gate.Scope.HasFlag(RemoteControlScope.Mouse))
                    .Select(p => new RemotePointer(p.Key, p.Value.Name, p.Value.Color, p.Value.PointerX, p.Value.PointerY, _holder == p.Key))];
        }
    }

    /// <summary>
    /// O controle de jogo de quem assiste vale sempre (sem pedir): só cria o registro, o controle virtual nasce na primeira vez
    /// que a pessoa mexe no dela. Falso quando o cargo dela não deixa. Mouse e teclado continuam desligados.
    /// </summary>
    public bool EnsureGamepad(Guid viewerId, string name, Guid? member = null)
    {
        if (!_authority.MayRequestRemoteControl(member)) return false;
        lock (_gate)
        {
            if (_entries.TryGetValue(viewerId, out var existing)) { existing.Baseline = true; return true; }
            _entries[viewerId] = new Entry(name, new RemoteInputGate(RemoteControlScope.Gamepad), PickColor()) { Id = viewerId, Baseline = true };
        }
        return true;
    }

    /// <summary>A pessoa saiu: tira tudo dela (solta o que estava pressionado) de vez, mesmo o controle de jogo.</summary>
    public void Forget(Guid viewerId)
    {
        Entry? entry;
        lock (_gate)
        {
            if (!_entries.Remove(viewerId, out entry)) return;
            Release(entry);
            entry.Pad?.Dispose();
            if (_holder == viewerId) EndHold();
            Interlocked.Increment(ref _pointerVersion);
        }
        if ((entry.Gate.Scope & (RemoteControlScope.Mouse | RemoteControlScope.Keyboard)) != 0) Changed?.Invoke();
    }

    private uint PickColor()
    {
        var used = _entries.Values.Select(e => e.Color).ToHashSet();
        return PointerPalette.Pick(used, Random.Shared);
    }

    /// <summary>Os cargos deixam esta pessoa pedir controle remoto (quem transmite ainda decide se libera).</summary>
    public bool MayRequest(Guid? member) => _authority.MayRequestRemoteControl(member);

    public RemoteControlScope ScopeOf(Guid viewerId)
    {
        lock (_gate) return _entries.TryGetValue(viewerId, out var entry) ? entry.Gate.Scope : RemoteControlScope.None;
    }

    /// <summary>
    /// Quem transmite libera (ou muda o que está liberado para) uma pessoa. <paramref name="scope"/> vazio é o mesmo que revogar.
    /// O controle de jogo vale sempre (1.7.5): ele entra em qualquer liberação; só <see cref="GrantOutcome.GrantedWithoutGamepad"/>
    /// avisa quando ele foi pedido e o driver do controle virtual não responde.
    /// </summary>
    public GrantOutcome Grant(Guid viewerId, string name, RemoteControlScope scope, Guid? member = null)
    {
        if ((scope & (RemoteControlScope.Mouse | RemoteControlScope.Keyboard)) == 0 && scope != RemoteControlScope.Gamepad)
        {
            Revoke(viewerId);
            return GrantOutcome.Granted;
        }
        if (!_authority.MayRequestRemoteControl(member)) return GrantOutcome.NotAllowed;
        var outcome = scope.HasFlag(RemoteControlScope.Gamepad) && !pads.DriverAvailable ? GrantOutcome.GrantedWithoutGamepad : GrantOutcome.Granted;
        scope |= RemoteControlScope.Gamepad;
        lock (_gate)
        {
            if (_entries.TryGetValue(viewerId, out var existing))
            {
                // Mudou o que vale: solta o que estava pressionado antes de valer o novo.
                Release(existing);
                existing.Gate.SetScope(scope);
            }
            else _entries[viewerId] = new Entry(name, new RemoteInputGate(scope), PickColor()) { Id = viewerId };
            Interlocked.Increment(ref _pointerVersion);
        }
        Log.Info($"Controle remoto: {name} liberado ({scope}).");
        Changed?.Invoke();
        return outcome;
    }

    /// <summary>
    /// Corta mouse e teclado de uma pessoa (solta tudo que estava pressionado). Quem tem o controle de jogo sempre ligado
    /// continua com ele; os outros saem do registro.
    /// </summary>
    public void Revoke(Guid viewerId)
    {
        Entry? entry;
        lock (_gate)
        {
            if (!_entries.TryGetValue(viewerId, out entry)) return;
            Release(entry);
            if (_holder == viewerId) EndHold();
            Interlocked.Increment(ref _pointerVersion);
            if (entry.Baseline)
            {
                var had = (entry.Gate.Scope & (RemoteControlScope.Mouse | RemoteControlScope.Keyboard)) != 0;
                entry.Gate.SetScope(RemoteControlScope.Gamepad);
                entry.HasPointer = false;
                if (!had) return;
            }
            else
            {
                _entries.Remove(viewerId);
                entry.Pad?.Dispose();
            }
        }
        Log.Info($"Controle remoto: {entry.Name} cortado.");
        Changed?.Invoke();
    }

    /// <summary>Tecla de pânico, fim da transmissão: corta o mouse e o teclado de todo mundo e solta tudo.</summary>
    public void RevokeAll()
    {
        var cut = false;
        lock (_gate)
        {
            foreach (var (id, entry) in _entries.ToList())
            {
                Release(entry);
                if ((entry.Gate.Scope & (RemoteControlScope.Mouse | RemoteControlScope.Keyboard)) != 0) cut = true;
                if (entry.Baseline)
                {
                    entry.Gate.SetScope(RemoteControlScope.Gamepad);
                    entry.HasPointer = false;
                }
                else { _entries.Remove(id); entry.Pad?.Dispose(); }
            }
            EndHold();
            Interlocked.Increment(ref _pointerVersion);
        }
        if (!cut) return;
        Log.Info("Controle remoto: todo o controle foi cortado.");
        Changed?.Invoke();
    }

    /// <summary>
    /// Entrada de uma pessoa (já aberta e conferida pelo canal de controle). Sem liberação, não faz nada.
    /// <paramref name="member"/>: quem é a pessoa no servidor (transmissões só para membros). (Segurança) A permissão do
    /// cargo é conferida de novo a cada pacote: quem perde "Pedir controle remoto" (ou é expulso) perde o controle na hora.
    /// </summary>
    public int Apply(Guid viewerId, IReadOnlyList<RemoteInputEvent> events, long nowMs, Guid? member = null)
    {
        if (!_authority.MayRequestRemoteControl(member))
        {
            Forget(viewerId);
            return 0;
        }
        lock (_gate)
        {
            if (!_entries.TryGetValue(viewerId, out var entry)) return 0;
            var accepted = entry.Gate.Filter(events, nowMs);
            foreach (var e in accepted) Execute(entry, e);
            return accepted.Count;
        }
    }

    private void Release(Entry entry)
    {
        foreach (var e in entry.Gate.ReleaseAll()) Execute(entry, e);
    }

    /// <summary>Termina a posse do mouse (quem segurava um botão foi cortado ou saiu): devolve o ponteiro real ao lugar de antes.</summary>
    private void EndHold()
    {
        _holder = null;
        if (_hostCursor is { } back) Inject(RemoteInputEvent.Move(back.X, back.Y) with { VirtualDesk = true });
        _hostCursor = null;
    }

    private void Inject(RemoteInputEvent e)
    {
        try { injector.Inject(e); }
        catch (Exception exception) { Log.Warn($"Controle remoto: {exception.Message}"); }
    }

    /// <summary>O ponteiro real vai até a seta desta pessoa (guardando onde ele estava, uma vez só por posse).</summary>
    private void MoveRealCursorTo(Entry entry)
    {
        if (_hostCursor is null && injector.CursorPosition() is { } at) _hostCursor = at;
        Inject(RemoteInputEvent.Move(entry.PointerX, entry.PointerY) with { VirtualDesk = true });
    }

    private void Execute(Entry entry, RemoteInputEvent e)
    {
        try
        {
            switch (e.Kind)
            {
                case RemoteInputKind.Gamepad:
                    if (entry.Pad is null && !e.Pad.IsNeutral && Environment.TickCount64 >= entry.NextPadTry)
                    {
                        // O controle virtual só nasce quando a pessoa mexe no dela (ninguém ganha um controle fantasma só por assistir).
                        entry.Pad = pads.Create();
                        if (entry.Pad is null) entry.NextPadTry = Environment.TickCount64 + 5_000;
                    }
                    entry.Pad?.Submit(e.Pad);
                    break;
                case RemoteInputKind.MouseMove:
                    // Fora da área transmitida o mouse não anda: sem área agora, o movimento é descartado.
                    if (area is not null)
                    {
                        if (area() is not { } where || where.Map(e.X, e.Y) is not { } point) break;
                        entry.PointerX = point.X;
                        entry.PointerY = point.Y;
                        entry.HasPointer = true;
                        Interlocked.Increment(ref _pointerVersion);
                    }
                    else
                    {
                        entry.PointerX = e.X;
                        entry.PointerY = e.Y;
                        entry.HasPointer = true;
                        Interlocked.Increment(ref _pointerVersion);
                    }
                    // Só quem está segurando um botão (arrastando) leva o ponteiro real junto; os outros só mexem a própria seta.
                    if (_holder == entry.Id) Inject(RemoteInputEvent.Move(entry.PointerX, entry.PointerY) with { VirtualDesk = true });
                    break;
                case RemoteInputKind.MouseButton:
                    if (e.Down)
                    {
                        // Sem seta ainda, sem área transmitida (janela minimizada) ou com outra pessoa segurando um botão: o clique não vale.
                        if (!entry.HasPointer || (area is not null && (area() is not { } now || now.Allowed.IsEmpty))) break;
                        if (_holder is { } other && other != entry.Id) break;
                        if (_holder is null) MoveRealCursorTo(entry);
                        _holder = entry.Id;
                        Inject(e);
                        Interlocked.Increment(ref _pointerVersion);
                    }
                    else
                    {
                        // Soltar um botão sempre vale (só de quem segurou).
                        if (_holder != entry.Id) break;
                        Inject(e);
                        if (!entry.Gate.AnyButtonHeld)
                        {
                            EndHold();
                            Interlocked.Increment(ref _pointerVersion);
                        }
                    }
                    break;
                case RemoteInputKind.Wheel:
                    if (!entry.HasPointer || (area is not null && (area() is not { } live || live.Allowed.IsEmpty))) break;
                    if (_holder is { } busy && busy != entry.Id) break;
                    if (_holder is null)
                    {
                        MoveRealCursorTo(entry);
                        Inject(e);
                        EndHold();
                    }
                    else Inject(e);
                    break;
                default:
                    injector.Inject(e);
                    break;
            }
        }
        catch (Exception exception) { Log.Warn($"Controle remoto: {exception.Message}"); }
    }

    public void Dispose()
    {
        RevokeAll();
        pads.Dispose();
    }

    private sealed class Entry(string name, RemoteInputGate gate, uint color)
    {
        public Guid Id { get; set; }
        public string Name { get; } = name;
        public RemoteInputGate Gate { get; } = gate;
        public uint Color { get; } = color;
        public IVirtualPad? Pad { get; set; }
        public bool Baseline { get; set; }
        public long NextPadTry { get; set; }
        public bool HasPointer { get; set; }
        public ushort PointerX { get; set; }
        public ushort PointerY { get; set; }
    }
}
