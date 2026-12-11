namespace ScreenFlow.Core.Room;

/// <summary>
/// (1.8.3) O que uma enquete de administração pode mudar no servidor. Qualquer membro abre uma; o resultado vale para todos.
/// Os valores são parte do protocolo (não renumerar).
/// </summary>
public enum AdminAction : byte
{
    /// <summary>Passar o dono do servidor para a pessoa escolhida.</summary>
    TransferOwner = 1,
    /// <summary>Silenciar a voz da pessoa por um tempo (ela continua ouvindo).</summary>
    MuteVoice = 2,
    /// <summary>Proibir a pessoa de ver e de mandar mensagens por um tempo.</summary>
    BanChat = 3,
    /// <summary>Proibir só de mandar mensagens (ainda lê) por um tempo.</summary>
    MuteChat = 4,
    /// <summary>Expulsar a pessoa do servidor por um tempo.</summary>
    Kick = 5,
    /// <summary>Tirar a pessoa dos canais de voz (desconectar) e impedir de entrar por um tempo.</summary>
    VoiceTimeout = 6,
    /// <summary>Travar um canal de texto: só quem tem cargo de administração escreve, por um tempo.</summary>
    LockChannel = 7,
    /// <summary>Modo lento: uma mensagem a cada 30 s por pessoa, por um tempo.</summary>
    SlowMode = 8,
    /// <summary>Mudar o nome do servidor (o texto é o nome novo).</summary>
    RenameServer = 9,
    /// <summary>Dar um cargo à pessoa (o texto é o id do cargo).</summary>
    GrantRole = 10,
    /// <summary>Tirar um cargo da pessoa (o texto é o id do cargo).</summary>
    RevokeRole = 11,
    /// <summary>Apagar as últimas mensagens da pessoa no chat (até <see cref="AdminPolls.MaxClearedMessages"/>).</summary>
    ClearMessages = 12,
    /// <summary>Fixar uma mensagem no canal (o texto é o id da mensagem).</summary>
    PinMessage = 13,
}

/// <summary>A ação pedida, com o alvo, a duração e o texto (cada ação usa só o que precisa).</summary>
public sealed record AdminActionSpec(AdminAction Action, Guid? Target = null, TimeSpan? Duration = null, string? Text = null);

/// <summary>Como uma enquete termina.</summary>
public enum AdminPollOutcome
{
    /// <summary>Ainda dá para votar.</summary>
    Open,
    /// <summary>Venceu o "sim": a ação vale.</summary>
    Passed,
    /// <summary>Venceu o "não", ou empatou sem o dono ter votado: nada muda.</summary>
    Rejected,
    /// <summary>Acabou o tempo sem votos suficientes (<see cref="AdminPolls.MinVoters"/>).</summary>
    NoQuorum,
}

/// <summary>O placar de uma enquete num instante.</summary>
public sealed record AdminPollResult(int YesPoints, int NoPoints, int Voters, bool OwnerVoted, bool OwnerVotedYes, AdminPollOutcome Outcome, string Reason);

/// <summary>Uma enquete de administração aberta neste PC (as regras estão em <see cref="AdminPolls"/>).</summary>
public sealed class AdminPoll
{
    private readonly Dictionary<Guid, bool> _votes = [];

    public AdminPoll(Guid id, AdminActionSpec spec, Guid initiator, DateTimeOffset opened, IReadOnlyCollection<Guid> eligible)
    {
        Id = id;
        Spec = spec;
        Initiator = initiator;
        Opened = opened;
        Eligible = eligible.ToHashSet();
    }

    public Guid Id { get; }
    public AdminActionSpec Spec { get; }
    public Guid Initiator { get; }
    /// <summary>Quando apareceu neste PC: o prazo conta daqui.</summary>
    public DateTimeOffset Opened { get; }
    /// <summary>Quem pode votar (o alvo de uma ação contra alguém fica de fora).</summary>
    public IReadOnlySet<Guid> Eligible { get; }
    public DateTimeOffset Deadline => Opened + AdminPolls.Window;

    public bool HasVoted(Guid voter) { lock (_votes) return _votes.ContainsKey(voter); }

    /// <summary>O voto de alguém (null: ainda não votou).</summary>
    public bool? VoteOf(Guid voter) { lock (_votes) return _votes.TryGetValue(voter, out var yes) ? yes : null; }

    /// <summary>Registra um voto. false: não pode votar, já votou ou a enquete já acabou.</summary>
    public bool Vote(Guid voter, bool yes, Guid owner, DateTimeOffset now)
    {
        if (!Eligible.Contains(voter) || Result(owner, now).Outcome != AdminPollOutcome.Open) return false;
        lock (_votes) return _votes.TryAdd(voter, yes);
    }

    /// <summary>
    /// O placar. O voto do dono vale <see cref="AdminPolls.OwnerPoints"/> pontos e o dos outros 1. A enquete acaba quando o tempo
    /// passa ou quando todo mundo que podia votar já votou. Ganha quem tem mais pontos; no empate ganha o lado do dono (se ele
    /// não votou, o empate rejeita). Com menos de <see cref="AdminPolls.MinVoters"/> votos não vale (a não ser que só dê para
    /// um votar).
    /// </summary>
    public AdminPollResult Result(Guid owner, DateTimeOffset now)
    {
        int yes = 0, no = 0, voters;
        bool ownerVoted = false, ownerYes = false;
        lock (_votes)
        {
            voters = _votes.Count;
            foreach (var (voter, vote) in _votes)
            {
                var points = voter == owner ? AdminPolls.OwnerPoints : 1;
                if (vote) yes += points; else no += points;
                if (voter == owner) { ownerVoted = true; ownerYes = vote; }
            }
        }
        var everyoneVoted = Eligible.Count > 0 && voters >= Eligible.Count;
        if (now < Deadline && !everyoneVoted)
            return new AdminPollResult(yes, no, voters, ownerVoted, ownerYes, AdminPollOutcome.Open, "Votação aberta.");
        var needed = Math.Min(AdminPolls.MinVoters, Eligible.Count);
        if (voters < needed)
            return new AdminPollResult(yes, no, voters, ownerVoted, ownerYes, AdminPollOutcome.NoQuorum, $"Poucos votos ({voters} de {needed} no mínimo).");
        if (yes > no) return new AdminPollResult(yes, no, voters, ownerVoted, ownerYes, AdminPollOutcome.Passed, "Aprovada pela maioria dos pontos.");
        if (no > yes) return new AdminPollResult(yes, no, voters, ownerVoted, ownerYes, AdminPollOutcome.Rejected, "Rejeitada pela maioria dos pontos.");
        // Empate: vale o lado em que o dono votou.
        if (!ownerVoted) return new AdminPollResult(yes, no, voters, false, false, AdminPollOutcome.Rejected, "Empate sem o voto do dono: nada muda.");
        return ownerYes
            ? new AdminPollResult(yes, no, voters, true, true, AdminPollOutcome.Passed, "Empate: venceu o lado do dono (sim).")
            : new AdminPollResult(yes, no, voters, true, false, AdminPollOutcome.Rejected, "Empate: venceu o lado do dono (não).");
    }
}

/// <summary>(1.8.3) As regras das enquetes de administração (sem rede nem assinatura: quem confere pacotes usa estas contas).</summary>
public static class AdminPolls
{
    /// <summary>Quanto tempo a enquete fica aberta para votar.</summary>
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(1);
    /// <summary>Pontos do voto do dono; o dos outros vale 1.</summary>
    public const int OwnerPoints = 2;
    /// <summary>Votos mínimos para a enquete valer (um membro sozinho não decide nada).</summary>
    public const int MinVoters = 2;
    /// <summary>Quanto uma pessoa espera para abrir outra enquete.</summary>
    public static readonly TimeSpan Cooldown = TimeSpan.FromMinutes(2);
    /// <summary>Enquetes abertas ao mesmo tempo no servidor.</summary>
    public const int MaxOpen = 4;
    public const int MaxClearedMessages = 20;
    public static readonly TimeSpan MinDuration = TimeSpan.FromMinutes(1);
    public static readonly TimeSpan MaxDuration = TimeSpan.FromHours(24);
    /// <summary>O tamanho máximo do texto (nome do servidor, id de cargo ou de mensagem).</summary>
    public const int MaxTextLength = 64;

    /// <summary>As durações oferecidas na tela.</summary>
    public static readonly IReadOnlyList<TimeSpan> DurationChoices =
        [TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(15), TimeSpan.FromHours(1), TimeSpan.FromHours(24)];

    /// <summary>A ação tem um alvo (uma pessoa)?</summary>
    public static bool NeedsTarget(AdminAction action) => action is AdminAction.TransferOwner or AdminAction.MuteVoice or AdminAction.BanChat
        or AdminAction.MuteChat or AdminAction.Kick or AdminAction.VoiceTimeout or AdminAction.GrantRole or AdminAction.RevokeRole or AdminAction.ClearMessages;

    /// <summary>A ação vale por um tempo?</summary>
    public static bool NeedsDuration(AdminAction action) => action is AdminAction.MuteVoice or AdminAction.BanChat or AdminAction.MuteChat
        or AdminAction.Kick or AdminAction.VoiceTimeout or AdminAction.LockChannel or AdminAction.SlowMode;

    /// <summary>A ação precisa de um texto?</summary>
    public static bool NeedsText(AdminAction action) => action is AdminAction.RenameServer or AdminAction.GrantRole or AdminAction.RevokeRole or AdminAction.PinMessage;

    /// <summary>A ação é contra uma pessoa (ela não vota e o dono não pode ser o alvo)?</summary>
    public static bool IsAgainstPerson(AdminAction action) => action is AdminAction.MuteVoice or AdminAction.BanChat or AdminAction.MuteChat
        or AdminAction.Kick or AdminAction.VoiceTimeout or AdminAction.ClearMessages;

    /// <summary>O nome da ação para a tela.</summary>
    public static string Title(AdminAction action) => action switch
    {
        AdminAction.TransferOwner => "Passar o servidor para",
        AdminAction.MuteVoice => "Silenciar a voz de",
        AdminAction.BanChat => "Proibir o chat (ver e escrever) de",
        AdminAction.MuteChat => "Proibir de escrever no chat",
        AdminAction.Kick => "Expulsar",
        AdminAction.VoiceTimeout => "Tirar da voz",
        AdminAction.LockChannel => "Travar o chat (só administração escreve)",
        AdminAction.SlowMode => "Modo lento no chat (1 mensagem a cada 30 s)",
        AdminAction.RenameServer => "Renomear o servidor",
        AdminAction.GrantRole => "Dar um cargo a",
        AdminAction.RevokeRole => "Tirar um cargo de",
        AdminAction.ClearMessages => "Apagar as últimas mensagens de",
        AdminAction.PinMessage => "Fixar uma mensagem",
        _ => action.ToString(),
    };

    /// <summary>
    /// Confere se o pedido é bem formado e permitido: o que a ação precisa está lá (e nada de sobra), a duração cabe nos limites,
    /// o alvo não é quem abriu nem, nas ações contra uma pessoa, o dono. Devolve o motivo da recusa ou null.
    /// </summary>
    public static string? Validate(AdminActionSpec spec, Guid initiator, Guid owner, IReadOnlyCollection<Guid> members)
    {
        if (!Enum.IsDefined(spec.Action)) return "Ação desconhecida.";
        if (NeedsTarget(spec.Action))
        {
            if (spec.Target is not { } target || target == Guid.Empty) return "Escolha uma pessoa.";
            if (!members.Contains(target)) return "Essa pessoa não está no servidor.";
            if (target == initiator && spec.Action is not AdminAction.GrantRole and not AdminAction.RevokeRole) return "Não dá para abrir uma enquete contra você mesmo.";
            if (IsAgainstPerson(spec.Action) && target == owner) return "O dono do servidor não pode ser alvo desta enquete.";
            if (spec.Action == AdminAction.TransferOwner && target == owner) return "Essa pessoa já é o dono.";
        }
        else if (spec.Target is not null) return "Esta ação não tem pessoa como alvo.";
        if (NeedsDuration(spec.Action))
        {
            if (spec.Duration is not { } duration || duration < MinDuration || duration > MaxDuration) return "A duração tem de ficar entre 1 minuto e 24 horas.";
        }
        else if (spec.Duration is not null) return "Esta ação não tem duração.";
        if (NeedsText(spec.Action))
        {
            if (string.IsNullOrWhiteSpace(spec.Text) || spec.Text.Length > MaxTextLength) return "Falta o texto (até 64 caracteres).";
        }
        else if (spec.Text is not null) return "Esta ação não tem texto.";
        return null;
    }

    /// <summary>Quem pode votar: os membros, menos o alvo das ações contra uma pessoa.</summary>
    public static IReadOnlyCollection<Guid> EligibleVoters(AdminActionSpec spec, IEnumerable<Guid> members)
        => members.Where(m => !(IsAgainstPerson(spec.Action) && spec.Target == m)).Distinct().ToList();
}

/// <summary>
/// As enquetes de administração em andamento (só guarda e confere regras; rede, assinatura e efeitos ficam com quem usa).
/// Seguro para várias threads.
/// </summary>
public sealed class AdminPollBook
{
    private readonly object _gate = new();
    private readonly Dictionary<Guid, AdminPoll> _polls = [];
    private readonly Dictionary<Guid, DateTimeOffset> _lastStart = [];

    /// <summary>Uma enquete mudou (aberta, voto novo ou terminou). Chamado fora do bloqueio.</summary>
    public event Action<AdminPoll>? Changed;

    public IReadOnlyList<AdminPoll> All { get { lock (_gate) return _polls.Values.OrderBy(p => p.Opened).ToList(); } }

    public AdminPoll? Find(Guid id) { lock (_gate) return _polls.GetValueOrDefault(id); }

    /// <summary>
    /// Abre uma enquete; quem abriu já vota "sim". Devolve a enquete ou null (e o motivo em <paramref name="problem"/>).
    /// </summary>
    public AdminPoll? Start(Guid pollId, AdminActionSpec spec, Guid initiator, Guid owner, IReadOnlyCollection<Guid> members, DateTimeOffset now, out string? problem)
    {
        problem = Check(pollId, spec, initiator, owner, members, now);
        if (problem is not null) return null;
        var eligible = AdminPolls.EligibleVoters(spec, members);
        if (!eligible.Contains(initiator)) { problem = "Quem abre a enquete precisa poder votar nela."; return null; }
        AdminPoll poll;
        lock (_gate)
        {
            Prune(now);
            if (_polls.ContainsKey(pollId)) { problem = "Enquete repetida."; return null; }
            var open = _polls.Values.Count(p => p.Result(owner, now).Outcome == AdminPollOutcome.Open);
            if (open >= AdminPolls.MaxOpen) { problem = "Já há enquetes demais abertas. Espere uma terminar."; return null; }
            if (_lastStart.TryGetValue(initiator, out var last) && now - last < AdminPolls.Cooldown)
            { problem = $"Espere {Math.Ceiling((AdminPolls.Cooldown - (now - last)).TotalSeconds):0} s para abrir outra enquete."; return null; }
            // Duas enquetes iguais ao mesmo tempo só atrapalham.
            if (_polls.Values.Any(p => p.Spec == spec && p.Result(owner, now).Outcome == AdminPollOutcome.Open)) { problem = "Já existe uma enquete igual aberta."; return null; }
            _lastStart[initiator] = now;
            poll = new AdminPoll(pollId, spec, initiator, now, eligible);
            _polls[pollId] = poll;
            poll.Vote(initiator, true, owner, now);
        }
        Changed?.Invoke(poll);
        return poll;
    }

    private static string? Check(Guid pollId, AdminActionSpec spec, Guid initiator, Guid owner, IReadOnlyCollection<Guid> members, DateTimeOffset now)
        => pollId == Guid.Empty ? "Enquete sem identificador." : !members.Contains(initiator) ? "Só membros abrem enquetes." : AdminPolls.Validate(spec, initiator, owner, members);

    /// <summary>Soma um voto. false: não valeu (repetido, fechada, sem direito).</summary>
    public bool Vote(Guid pollId, Guid voter, bool yes, Guid owner, DateTimeOffset now)
    {
        var poll = Find(pollId);
        if (poll is null || !poll.Vote(voter, yes, owner, now)) return false;
        Changed?.Invoke(poll);
        return true;
    }

    /// <summary>Tira da lista o que já terminou há mais de 30 minutos (chamar com o bloqueio).</summary>
    private void Prune(DateTimeOffset now)
    {
        foreach (var id in _polls.Where(p => now - p.Value.Deadline > TimeSpan.FromMinutes(30)).Select(p => p.Key).ToList()) _polls.Remove(id);
    }
}
