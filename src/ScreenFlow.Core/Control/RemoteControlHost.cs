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
/// O lado de quem transmite do controle remoto (1.6.0): guarda quem está liberado e para quê, passa a entrada pela
/// <see cref="RemoteInputGate"/> e só então executa no Windows. Nada é liberado por padrão e nada vem de quem assiste:
/// só <see cref="Grant"/>, chamado pelo host, liga. <see cref="Revoke"/> e <see cref="RevokeAll"/> (tecla de pânico) cortam na
/// hora e soltam tudo que estava pressionado.
/// </summary>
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

    /// <summary>Mudou quem está liberado. Chamado fora da thread da interface.</summary>
    public event Action? Changed;

    public bool GamepadDriverAvailable => pads.DriverAvailable;

    public IReadOnlyList<ControlGrantInfo> Grants
    {
        get { lock (_gate) return [.. _entries.Select(p => new ControlGrantInfo(p.Key, p.Value.Name, p.Value.Gate.Scope))]; }
    }

    /// <summary>Os cargos deixam esta pessoa pedir controle remoto (quem transmite ainda decide se libera).</summary>
    public bool MayRequest(Guid? member) => _authority.MayRequestRemoteControl(member);

    public RemoteControlScope ScopeOf(Guid viewerId)
    {
        lock (_gate) return _entries.TryGetValue(viewerId, out var entry) ? entry.Gate.Scope : RemoteControlScope.None;
    }

    /// <summary>Quem transmite libera (ou muda o que está liberado para) uma pessoa. <paramref name="scope"/> vazio é o mesmo que revogar.</summary>
    public GrantOutcome Grant(Guid viewerId, string name, RemoteControlScope scope, Guid? member = null)
    {
        if (scope == RemoteControlScope.None) { Revoke(viewerId); return GrantOutcome.Granted; }
        if (!_authority.MayRequestRemoteControl(member)) return GrantOutcome.NotAllowed;
        var outcome = GrantOutcome.Granted;
        lock (_gate)
        {
            if (_entries.TryGetValue(viewerId, out var existing))
            {
                // Mudou o que vale: solta o que estava pressionado antes de valer o novo.
                Release(existing);
                existing.Pad?.Dispose();
                existing.Pad = null;
                existing.Gate.SetScope(scope);
                if (scope.HasFlag(RemoteControlScope.Gamepad) && (existing.Pad = pads.Create()) is null)
                    (outcome, scope) = Downgrade(existing, scope);
            }
            else
            {
                var entry = new Entry(name, new RemoteInputGate(scope));
                if (scope.HasFlag(RemoteControlScope.Gamepad) && (entry.Pad = pads.Create()) is null)
                    (outcome, scope) = Downgrade(entry, scope);
                _entries[viewerId] = entry;
            }
            if (scope == RemoteControlScope.None) _entries.Remove(viewerId);
        }
        Log.Info($"Controle remoto: {name} liberado ({scope}).");
        Changed?.Invoke();
        return outcome;
    }

    private static (GrantOutcome, RemoteControlScope) Downgrade(Entry entry, RemoteControlScope scope)
    {
        var reduced = scope & ~RemoteControlScope.Gamepad;
        entry.Gate.SetScope(reduced);
        return (GrantOutcome.GrantedWithoutGamepad, reduced);
    }

    public void Revoke(Guid viewerId)
    {
        Entry? entry;
        lock (_gate)
        {
            if (!_entries.Remove(viewerId, out entry)) return;
            Release(entry);
            entry.Pad?.Dispose();
        }
        Log.Info($"Controle remoto: {entry.Name} cortado.");
        Changed?.Invoke();
    }

    /// <summary>Tecla de pânico, fim da transmissão: corta todo mundo e solta tudo.</summary>
    public void RevokeAll()
    {
        List<Entry> all;
        lock (_gate)
        {
            all = [.. _entries.Values];
            _entries.Clear();
            foreach (var entry in all) { Release(entry); entry.Pad?.Dispose(); }
        }
        if (all.Count == 0) return;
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
            Revoke(viewerId);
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

    private void Execute(Entry entry, RemoteInputEvent e)
    {
        try
        {
            if (e.Kind == RemoteInputKind.Gamepad) entry.Pad?.Submit(e.Pad);
            else if (e.Kind == RemoteInputKind.MouseMove && area is not null)
            {
                // Fora da área transmitida o mouse não anda: sem área agora, o movimento é descartado.
                if (area() is { } where && where.Map(e.X, e.Y) is { } point) injector.Inject(e with { X = point.X, Y = point.Y, VirtualDesk = true });
            }
            else if (area is not null && (e.Kind == RemoteInputKind.Wheel || (e.Kind == RemoteInputKind.MouseButton && e.Down))
                     && (area() is not { } now || now.Allowed.IsEmpty))
            {
                // Sem área transmitida (janela minimizada), cliques e rolagem não valem; soltar um botão sempre vale.
            }
            else injector.Inject(e);
        }
        catch (Exception exception) { Log.Warn($"Controle remoto: {exception.Message}"); }
    }

    public void Dispose()
    {
        RevokeAll();
        pads.Dispose();
    }

    private sealed class Entry(string name, RemoteInputGate gate)
    {
        public string Name { get; } = name;
        public RemoteInputGate Gate { get; } = gate;
        public IVirtualPad? Pad { get; set; }
    }
}
