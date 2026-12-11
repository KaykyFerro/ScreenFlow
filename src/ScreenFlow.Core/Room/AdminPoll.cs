using System.Buffers.Binary;

namespace ScreenFlow.Core.Room;

/// <summary>
/// (1.8.3) O que uma enquete de administração pode mudar no servidor. Qualquer membro com a permissão de abrir enquetes pede;
/// o resultado vale para todos. Os números vão nos pacotes e nas provas assinadas: nunca renumerar, só acrescentar.
/// </summary>
public enum AdminAction : byte
{
    /// <summary>Passar o dono do servidor para a pessoa escolhida.</summary>
    TransferOwner = 1,
    /// <summary>Silenciar o microfone da pessoa nas chamadas por um tempo (ela continua ouvindo).</summary>
    MuteVoice = 2,
    /// <summary>Proibir a pessoa de ver e de mandar mensagens no chat por um tempo.</summary>
    BanChat = 3,
    /// <summary>Proibir só de mandar mensagens (ela ainda lê) por um tempo.</summary>
    MuteChat = 4,
    /// <summary>Expulsar a pessoa do servidor por um tempo (até 24 horas).</summary>
    Kick = 5,
    /// <summary>Tirar a pessoa da chamada de voz e impedir de entrar nela por um tempo.</summary>
    VoiceTimeout = 6,
    /// <summary>Ensurdecer a pessoa por um tempo: ela não ouve a chamada (e continua podendo ler o chat).</summary>
    Deafen = 7,
    /// <summary>Modo lento só para a pessoa: no máximo uma mensagem a cada <see cref="AdminPolls.SlowChatSeconds"/> segundos.</summary>
    SlowChat = 8,
}

/// <summary>O que a enquete pede: a ação, a pessoa e, nas que valem por um tempo, quanto tempo (em segundos).</summary>
public readonly record struct AdminActionSpec(AdminAction Action, Guid Target, int DurationSeconds)
{
    public const int WireBytes = 1 + 16 + 4;

    public TimeSpan Duration => TimeSpan.FromSeconds(DurationSeconds);

    public void Write(Span<byte> destination)
    {
        destination[0] = (byte)Action;
        Target.TryWriteBytes(destination.Slice(1, 16), bigEndian: true, out _);
        BinaryPrimitives.WriteInt32BigEndian(destination[17..], DurationSeconds);
    }

    public byte[] ToBytes()
    {
        var bytes = new byte[WireBytes];
        Write(bytes);
        return bytes;
    }

    public static AdminActionSpec? Read(ReadOnlySpan<byte> data)
    {
        if (data.Length != WireBytes || !Enum.IsDefined((AdminAction)data[0])) return null;
        return new AdminActionSpec((AdminAction)data[0], new Guid(data.Slice(1, 16), bigEndian: true), BinaryPrimitives.ReadInt32BigEndian(data[17..]));
    }
}

/// <summary>Um voto assinado: a chave de quem votou é a registrada nos cargos (por isso não vai junto).</summary>
public sealed record AdminVote(bool Yes, byte[] Signature);

/// <summary>Como uma enquete está agora neste PC.</summary>
public enum AdminPollOutcome
{
    /// <summary>Ainda dá para votar e ainda pode passar.</summary>
    Open,
    /// <summary>Tem pontos suficientes: a ação vale (quem abriu assina).</summary>
    Passed,
    /// <summary>Nem com todos os votos que faltam passa.</summary>
    Rejected,
    /// <summary>Acabou o tempo sem pontos suficientes.</summary>
    Expired,
}

/// <summary>Uma enquete de administração aberta neste PC (as regras estão em <see cref="AdminPolls"/>).</summary>
public sealed class AdminPoll
{
    private readonly Dictionary<Guid, AdminVote> _votes = [];

    public AdminPoll(Guid id, AdminActionSpec spec, Guid initiator, long started, int eligible, DateTimeOffset opened)
    {
        Id = id;
        Spec = spec;
        Initiator = initiator;
        Started = started;
        Eligible = Math.Clamp(eligible, 0, byte.MaxValue);
        Opened = opened;
    }

    public Guid Id { get; }
    public AdminActionSpec Spec { get; }
    public Guid Initiator { get; }
    /// <summary>Quando a enquete foi aberta (ms desde 1970, no relógio de quem abriu): entra na assinatura dos votos.</summary>
    public long Started { get; }
    /// <summary>Quantas pessoas podem votar (o dono entra nessa conta e vale um ponto a mais, veja <see cref="TotalPoints"/>).</summary>
    public int Eligible { get; }
    /// <summary>Quando esta enquete apareceu neste PC (o prazo conta daqui).</summary>
    public DateTimeOffset Opened { get; }
    public DateTimeOffset Deadline => Opened + AdminPolls.Window;
    /// <summary>O dono (para contar o voto dele em dobro). Preenchido por quem abre a enquete aqui.</summary>
    public Guid Owner { get; internal set; }
    public bool Resolved { get; set; }

    /// <summary>Pontos em jogo: um por pessoa que pode votar, mais um para o voto do dono valer dois.</summary>
    public int TotalPoints => AdminPolls.TotalPoints(Eligible);

    public int YesPoints { get { lock (_votes) return _votes.Where(v => v.Value.Yes).Sum(v => AdminPolls.PointsOf(v.Key, Owner)); } }
    public int NoPoints { get { lock (_votes) return _votes.Where(v => !v.Value.Yes).Sum(v => AdminPolls.PointsOf(v.Key, Owner)); } }
    public int Voters { get { lock (_votes) return _votes.Count; } }
    public bool OwnerVotedYes { get { lock (_votes) return _votes.TryGetValue(Owner, out var v) && v.Yes; } }
    public bool OwnerVotedNo { get { lock (_votes) return _votes.TryGetValue(Owner, out var v) && !v.Yes; } }

    public bool HasVoted(Guid voter) { lock (_votes) return _votes.ContainsKey(voter); }
    public AdminVote? VoteOf(Guid voter) { lock (_votes) return _votes.GetValueOrDefault(voter); }

    internal bool Add(Guid voter, AdminVote vote) { lock (_votes) return _votes.TryAdd(voter, vote); }

    public bool IsOpen(DateTimeOffset now) => !Resolved && now < Deadline;

    /// <summary>
    /// Passou: mais da metade dos pontos disse sim, ou metade exata com o sim do dono (no empate vale o lado do dono),
    /// e pelo menos <see cref="AdminPolls.MinVoters"/> pessoas votaram. Só os "sim" entram na conta porque são os que se
    /// consegue provar para os outros PCs.
    /// </summary>
    public bool Passed => AdminPolls.Passes(YesPoints, TotalPoints, OwnerVotedYes, Voters);

    public AdminPollOutcome OutcomeAt(DateTimeOffset now)
    {
        if (Passed) return AdminPollOutcome.Passed;
        // Mesmo que todo mundo que falta vote "sim", dá?
        var best = TotalPoints - NoPoints;
        var couldPass = AdminPolls.Passes(best, TotalPoints, !OwnerVotedNo, Math.Max(Voters, AdminPolls.MinVoters));
        if (!couldPass) return AdminPollOutcome.Rejected;
        return IsOpen(now) ? AdminPollOutcome.Open : AdminPollOutcome.Expired;
    }

    /// <summary>Os votos "sim" (quem abriu primeiro, depois o dono, depois por id).</summary>
    public IReadOnlyList<(Guid Voter, AdminVote Vote)> YesVotes()
    {
        lock (_votes)
            return _votes.Where(p => p.Value.Yes).Select(p => (p.Key, p.Value))
                .OrderByDescending(p => p.Key == Initiator).ThenByDescending(p => p.Key == Owner).ThenBy(p => p.Key).ToList();
    }
}

/// <summary>
/// (1.8.3) As regras das enquetes de administração. Cada voto é assinado com a chave do servidor da pessoa (a mesma dos
/// cargos) e preso à ação pedida: um "sim" para silenciar não serve para expulsar. Quando passa, quem abriu assina a ação e
/// anexa os votos "sim" como prova; todo PC confere a prova sozinho (<see cref="VerifyProof"/>).
/// </summary>
/// <remarks>
/// A regra é "mais da metade dos <b>pontos de quem pode votar</b>": o dono vale 2, os outros 1, e a conta usa quantas
/// pessoas podiam votar (não quantas votaram). É a única forma de provar o resultado para os outros PCs, porque quem monta
/// a prova poderia esconder os votos "não". Num empate exato, vale o lado do dono (só se ele votou sim; se votou não ou
/// não votou, nada muda). O prazo de 1 minuto e a lista de votos "não" só valem na tela de cada PC: a prova assinada
/// também não consegue provar a hora de cada voto (quem abriu tem 10 minutos para assinar). Limite honesto: a identidade
/// de cada pessoa é só o id que ela diz ter e a chave que o dono registrou; quem sabe a chave do servidor e cadastra ids
/// falsos não é barrado por isto (o dono continua mandando).
/// </remarks>
public static class AdminPolls
{
    /// <summary>Quanto tempo a enquete fica aberta para votar.</summary>
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(1);
    /// <summary>Quanto tempo depois de aberta a ação ainda pode ser assinada (e valer como prova).</summary>
    public static readonly TimeSpan SignWindow = TimeSpan.FromMinutes(10);
    /// <summary>Pontos do voto do dono; o dos outros vale 1.</summary>
    public const int OwnerPoints = 2;
    /// <summary>Votos mínimos para a ação valer (uma pessoa sozinha não decide nada).</summary>
    public const int MinVoters = 2;
    /// <summary>Pessoas que podem votar no mínimo para valer abrir a enquete.</summary>
    public const int MinEligible = 2;
    /// <summary>Quantos votos cabem na prova (cada um tem 80 bytes).</summary>
    public const int MaxProofVotes = 10;
    /// <summary>Limite de eleitores para que a maioria real caiba na prova assinada.</summary>
    public const int MaxEligibleVoters = 18;
    /// <summary>Quanto uma pessoa espera para abrir outra enquete.</summary>
    public static readonly TimeSpan Cooldown = TimeSpan.FromMinutes(2);
    public const int MaxOpen = 4;
    public static readonly TimeSpan MinDuration = TimeSpan.FromMinutes(1);
    public static readonly TimeSpan MaxDuration = TimeSpan.FromHours(24);

    /// <summary>As durações oferecidas na tela.</summary>
    public static readonly IReadOnlyList<TimeSpan> DurationChoices =
        [TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(15), TimeSpan.FromHours(1), TimeSpan.FromHours(24)];

    private const int VoteBytes = 16 + SpaceSigner.SignatureBytes;
    private const int ProofHeaderBytes = 2 + 16 + 8 + 1 + 1 + AdminActionSpec.WireBytes;

    public static int PointsOf(Guid voter, Guid owner) => voter == owner && owner != Guid.Empty ? OwnerPoints : 1;

    public static int TotalPoints(int eligible) => eligible + OwnerPoints - 1;

    /// <summary>A regra de passar (veja a observação da classe).</summary>
    public static bool Passes(int yesPoints, int totalPoints, bool ownerYes, int voters)
        => voters >= MinVoters && (yesPoints * 2 > totalPoints || (yesPoints * 2 == totalPoints && ownerYes));

    /// <summary>Veja <see cref="AdminPollEntries.ValidateDecree"/>.</summary>
    public static bool ValidateDecree(ReadOnlySpan<byte> tag, GovernanceEntry entry, SpaceGovernanceState state) => AdminPollEntries.ValidateDecree(tag, entry, state);

    /// <summary>(1.8.3) O modo lento da enquete: uma mensagem a cada tantos segundos.</summary>
    public const int SlowChatSeconds = 15;

    /// <summary>A ação vale por um tempo?</summary>
    public static bool NeedsDuration(AdminAction action) => action != AdminAction.TransferOwner;

    /// <summary>A ação é contra uma pessoa (ela não vota e o dono não pode ser o alvo)?</summary>
    public static bool IsAgainstPerson(AdminAction action) => action != AdminAction.TransferOwner;

    /// <summary>O nome da ação para a tela.</summary>
    public static string Title(AdminAction action) => action switch
    {
        AdminAction.TransferOwner => "Passar o servidor para",
        AdminAction.MuteVoice => "Silenciar a voz de",
        AdminAction.BanChat => "Proibir o chat (ver e escrever) de",
        AdminAction.MuteChat => "Proibir de escrever no chat",
        AdminAction.Kick => "Expulsar",
        AdminAction.VoiceTimeout => "Tirar da chamada de voz",
        AdminAction.Deafen => "Ensurdecer na chamada",
        AdminAction.SlowChat => "Modo lento no chat para",
        _ => action.ToString(),
    };

    /// <summary>Todas as ações, na ordem da tela.</summary>
    public static IReadOnlyList<AdminAction> All { get; } =
        [AdminAction.MuteVoice, AdminAction.Deafen, AdminAction.MuteChat, AdminAction.SlowChat, AdminAction.BanChat, AdminAction.VoiceTimeout, AdminAction.Kick, AdminAction.TransferOwner];

    /// <summary>Confere a forma do pedido (a ação existe e a duração, quando precisa, cabe nos limites).</summary>
    public static string? CheckShape(AdminActionSpec spec)
    {
        if (!Enum.IsDefined(spec.Action)) return "Ação desconhecida.";
        if (spec.Target == Guid.Empty) return "Escolha uma pessoa.";
        if (NeedsDuration(spec.Action))
        {
            var duration = spec.Duration;
            if (duration < MinDuration || duration > MaxDuration) return "A duração tem de ficar entre 1 minuto e 24 horas.";
        }
        else if (spec.DurationSeconds != 0) return "Esta ação não tem duração.";
        return null;
    }

    /// <summary>
    /// Quem abre pode abrir (tem a permissão e pode votar) e o alvo vale: contra uma pessoa, ela não é o dono, não é quem
    /// abre e não está acima de quem abre (sem isso, alguns ids cadastrados tirariam um moderador); na troca de dono, a
    /// pessoa já tem a chave de assinatura registrada e não é o dono atual. Devolve o motivo da recusa ou null.
    /// </summary>
    public static string? CanStart(SpaceGovernanceState state, Guid initiator, AdminActionSpec spec)
    {
        if (CheckShape(spec) is { } shape) return shape;
        if (!state.HasOwner) return "Este servidor ainda não tem dono.";
        if (!state.Can(initiator, SpacePermission.StartKickPoll)) return "Você não pode abrir enquetes neste servidor.";
        if (!CanVote(state, initiator, spec)) return "Você não pode votar nesta enquete.";
        if (state.IsOwner(spec.Target)) return spec.Action == AdminAction.TransferOwner ? "Essa pessoa já é o dono." : "O dono do servidor não pode ser alvo de enquete.";
        if (IsAgainstPerson(spec.Action))
        {
            if (initiator == spec.Target) return "Não dá para abrir uma enquete contra você mesmo.";
            if (state.RankOf(spec.Target) > state.RankOf(initiator)) return "Essa pessoa está acima de você no servidor.";
        }
        else if (state.KeyOf(spec.Target) is null) return "Essa pessoa ainda não tem chave de assinatura neste servidor.";
        return null;
    }

    /// <summary>Somente membros com chave de assinatura registrada nos cargos podem votar (ids inventados não contam).</summary>
    public static bool CanVote(SpaceGovernanceState state, Guid voter, AdminActionSpec spec)
        => !(IsAgainstPerson(spec.Action) && voter == spec.Target) && state.KeyOf(voter) is not null && state.Can(voter, SpacePermission.VoteKick);

    /// <summary>Quantas pessoas cadastradas podem votar (inclui o dono, exclui o alvo das ações contra uma pessoa).</summary>
    public static int EligibleVoterCount(SpaceGovernanceState state, AdminActionSpec spec)
    {
        var count = state.Members.Keys.Count(member => !state.IsOwner(member) && CanVote(state, member, spec));
        if (state.Charter is { } charter && CanVote(state, charter.Owner, spec)) count++;
        return count;
    }

    /// <summary>O texto que cada voto assina (preso à etiqueta do servidor, à enquete, ao pedido e a quem vota).</summary>
    public static byte[] VoteData(ReadOnlySpan<byte> tag, Guid pollId, AdminActionSpec spec, long started, Guid voter, bool yes)
    {
        var data = new byte[8 + tag.Length + 16 + AdminActionSpec.WireBytes + 8 + 16 + 1];
        "SFAPOLL1"u8.CopyTo(data);
        var offset = 8;
        tag.CopyTo(data.AsSpan(offset)); offset += tag.Length;
        pollId.TryWriteBytes(data.AsSpan(offset, 16), bigEndian: true, out _); offset += 16;
        spec.Write(data.AsSpan(offset)); offset += AdminActionSpec.WireBytes;
        BinaryPrimitives.WriteInt64BigEndian(data.AsSpan(offset), started); offset += 8;
        voter.TryWriteBytes(data.AsSpan(offset, 16), bigEndian: true, out _); offset += 16;
        data[offset] = (byte)(yes ? 1 : 0);
        return data;
    }

    public static AdminVote SignVote(SpaceSigner signer, ReadOnlySpan<byte> tag, AdminPoll poll, Guid voter, bool yes)
        => new(yes, signer.Sign(VoteData(tag, poll.Id, poll.Spec, poll.Started, voter, yes)));

    public static bool VerifyVote(ReadOnlySpan<byte> tag, byte[] voterKey, Guid pollId, AdminActionSpec spec, long started, Guid voter, AdminVote vote)
        => vote.Signature.Length == SpaceSigner.SignatureBytes && SpaceSigner.Verify(voterKey, VoteData(tag, pollId, spec, started, voter, vote.Yes), vote.Signature);

    /// <summary>O que quem abre assina: servidor, id da enquete, pedido, autor, horário e número de pessoas que podem votar.</summary>
    public static byte[] StartData(ReadOnlySpan<byte> tag, Guid pollId, AdminActionSpec spec, long started, int eligible, Guid initiator)
    {
        var data = new byte[13 + tag.Length + 16 + AdminActionSpec.WireBytes + 16 + 8 + 1];
        "SFAPOLLSTART1"u8.CopyTo(data);
        var offset = 13;
        tag.CopyTo(data.AsSpan(offset)); offset += tag.Length;
        pollId.TryWriteBytes(data.AsSpan(offset, 16), bigEndian: true, out _); offset += 16;
        spec.Write(data.AsSpan(offset)); offset += AdminActionSpec.WireBytes;
        initiator.TryWriteBytes(data.AsSpan(offset, 16), bigEndian: true, out _); offset += 16;
        BinaryPrimitives.WriteInt64BigEndian(data.AsSpan(offset), started); offset += 8;
        data[offset] = (byte)Math.Clamp(eligible, 0, byte.MaxValue);
        return data;
    }

    /// <summary>Confere a abertura assinada: o autor pode abrir, o número de eleitores bate com o que este PC calcula e a assinatura é dele.</summary>
    public static bool VerifyStart(ReadOnlySpan<byte> tag, SpaceGovernanceState state, Guid initiator, Guid pollId, AdminActionSpec spec, long started, int eligible, byte[] signature)
    {
        if (pollId == Guid.Empty || signature.Length != SpaceSigner.SignatureBytes || CanStart(state, initiator, spec) is not null) return false;
        if (eligible < MinEligible || eligible > MaxEligibleVoters || eligible != EligibleVoterCount(state, spec)) return false;
        return state.KeyOf(initiator) is { } key && SpaceSigner.Verify(key, StartData(tag, pollId, spec, started, eligible, initiator), signature);
    }

    /// <summary>A prova que acompanha a ação: os votos "sim" assinados (null se a enquete ainda não passou).</summary>
    public static byte[]? BuildProof(AdminPoll poll)
    {
        if (!poll.Passed) return null;
        var yes = poll.YesVotes();
        if (yes.Count == 0 || yes[0].Voter != poll.Initiator || yes.Count > MaxProofVotes) return null;
        var proof = new byte[ProofHeaderBytes + yes.Count * VoteBytes];
        proof[0] = (byte)'A';
        proof[1] = (byte)'1';
        poll.Id.TryWriteBytes(proof.AsSpan(2, 16), bigEndian: true, out _);
        BinaryPrimitives.WriteInt64BigEndian(proof.AsSpan(18), poll.Started);
        proof[26] = (byte)poll.Eligible;
        proof[27] = (byte)yes.Count;
        poll.Spec.Write(proof.AsSpan(28));
        var offset = ProofHeaderBytes;
        foreach (var (voter, vote) in yes)
        {
            voter.TryWriteBytes(proof.AsSpan(offset, 16), bigEndian: true, out _); offset += 16;
            vote.Signature.CopyTo(proof, offset); offset += SpaceSigner.SignatureBytes;
        }
        return proof;
    }

    /// <summary>Quem abriu a enquete (o primeiro voto da prova), ou null se a prova não tem o formato.</summary>
    public static Guid? ProofAuthor(byte[] proof)
        => proof.Length >= ProofHeaderBytes + VoteBytes && proof[0] == 'A' && proof[1] == '1' ? new Guid(proof.AsSpan(ProofHeaderBytes, 16), bigEndian: true) : null;

    /// <summary>O pedido que a prova diz (sem conferir mais nada), ou null se a prova não é de uma enquete de administração.</summary>
    public static AdminActionSpec? SpecOf(byte[] proof)
        => proof.Length >= ProofHeaderBytes && proof[0] == 'A' && proof[1] == '1' ? AdminActionSpec.Read(proof.AsSpan(28, AdminActionSpec.WireBytes)) : null;

    /// <summary>
    /// A regra que todo PC usa para aceitar uma ação por enquete (determinística: só olha a prova e os cargos). Confere o
    /// formato, o pedido, o número de eleitores, a hora (a ação foi assinada até <see cref="SignWindow"/> depois da abertura),
    /// cada voto (membro com chave registrada, permissão e assinatura) e se os pontos "sim" bastam. <paramref name="author"/>
    /// precisa ter aberto a enquete (primeiro voto) e ser quem assinou a ação (<paramref name="authorSigned"/>).
    /// </summary>
    public static bool VerifyProof(ReadOnlySpan<byte> tag, byte[] proof, Guid author, long version, SpaceGovernanceState state, Func<byte[], bool> authorSigned, out AdminActionSpec spec)
    {
        spec = default;
        if (proof.Length < ProofHeaderBytes || proof[0] != 'A' || proof[1] != '1') return false;
        var pollId = new Guid(proof.AsSpan(2, 16), bigEndian: true);
        var started = BinaryPrimitives.ReadInt64BigEndian(proof.AsSpan(18));
        int eligible = proof[26], count = proof[27];
        if (AdminActionSpec.Read(proof.AsSpan(28, AdminActionSpec.WireBytes)) is not { } read) return false;
        spec = read;
        if (pollId == Guid.Empty || count == 0 || count > MaxProofVotes || proof.Length != ProofHeaderBytes + count * VoteBytes) return false;
        if (CanStart(state, author, spec) is not null) return false;
        if (eligible < MinEligible || eligible > MaxEligibleVoters || eligible != EligibleVoterCount(state, spec)) return false;
        if (version < started || version - started > (long)SignWindow.TotalMilliseconds) return false;
        var owner = state.Owner ?? Guid.Empty;
        var seen = new HashSet<Guid>();
        byte[]? authorKey = null;
        var points = 0;
        var ownerYes = false;
        var offset = ProofHeaderBytes;
        for (var i = 0; i < count; i++, offset += VoteBytes)
        {
            var voter = new Guid(proof.AsSpan(offset, 16), bigEndian: true);
            if (voter == Guid.Empty || !seen.Add(voter) || !CanVote(state, voter, spec) || state.KeyOf(voter) is not { } key) return false;
            var vote = new AdminVote(true, proof.AsSpan(offset + 16, SpaceSigner.SignatureBytes).ToArray());
            if (!VerifyVote(tag, key, pollId, spec, started, voter, vote)) return false;
            if (i == 0 && voter != author) return false;
            if (voter == author) authorKey = key;
            if (voter == owner) ownerYes = true;
            points += PointsOf(voter, owner);
        }
        return authorKey is not null && Passes(points, TotalPoints(eligible), ownerYes, count) && authorSigned(authorKey);
    }
}

public static class AdminPollEntries
{
    /// <summary>
    /// Um castigo por tempo (silenciar a voz, proibir o chat, tirar da voz) decidido por enquete: o registro confere a prova,
    /// vale pela duração pedida (e nunca mais que ela) e é do mesmo alvo e da mesma ação da prova.
    /// </summary>
    public static bool ValidateDecree(ReadOnlySpan<byte> tag, GovernanceEntry entry, SpaceGovernanceState state)
    {
        if (entry.Kind != GovernanceKind.Decree || !DecreeKey.TryParse(entry.Key, out var target, out var action)
            || GovernancePayload.ReadDecree(entry.Payload) is not { } decree) return false;
        if (decree.Action != action || action is AdminAction.TransferOwner or AdminAction.Kick) return false;
        var length = decree.Until - entry.Version;
        if (length <= 0 || length > (long)AdminPolls.MaxDuration.TotalMilliseconds + 1000) return false;
        var tagCopy = tag.ToArray();
        if (!AdminPolls.VerifyProof(tagCopy, decree.Proof, entry.Author, entry.Version, state, key => entry.VerifyWith(tagCopy, key), out var spec)) return false;
        return spec.Action == action && spec.Target == target && length <= (long)spec.Duration.TotalMilliseconds + 1000;
    }

    /// <summary>Uma expulsão por enquete de administração (a prova começa com "A1"): vale pela duração pedida.</summary>
    public static bool ValidateKick(ReadOnlySpan<byte> tag, GovernanceEntry entry, SpaceSanction sanction, SpaceGovernanceState state)
    {
        if (entry.Kind != GovernanceKind.Sanction || entry.Target is not { } target || sanction.Lifted || sanction.IsPermanent) return false;
        var length = sanction.Until - entry.Version;
        if (length <= 0) return false;
        var tagCopy = tag.ToArray();
        if (!AdminPolls.VerifyProof(tagCopy, sanction.Proof, entry.Author, entry.Version, state, key => entry.VerifyWith(tagCopy, key), out var spec)) return false;
        return spec.Action == AdminAction.Kick && spec.Target == target && length <= (long)spec.Duration.TotalMilliseconds + 1000;
    }
}

/// <summary>
/// As enquetes de administração em andamento num servidor (só guarda e confere; quem manda pacotes e mostra na tela é o
/// app). Seguro para várias threads.
/// </summary>
public sealed class AdminPollBook
{
    private readonly object _gate = new();
    private readonly Dictionary<Guid, AdminPoll> _polls = [];
    private readonly Dictionary<Guid, DateTimeOffset> _lastStart = [];

    /// <summary>Uma enquete mudou (nova, voto novo, passou ou acabou). Chamado fora do bloqueio.</summary>
    public event Action<AdminPoll>? Changed;

    public IReadOnlyList<AdminPoll> All { get { lock (_gate) return _polls.Values.OrderBy(p => p.Opened).ToList(); } }

    public IReadOnlyList<AdminPoll> Open(DateTimeOffset now)
    {
        lock (_gate) return _polls.Values.Where(p => p.IsOpen(now)).OrderBy(p => p.Opened).ToList();
    }

    public AdminPoll? Find(Guid id)
    {
        lock (_gate) return _polls.GetValueOrDefault(id);
    }

    /// <summary>
    /// Registra a enquete que alguém abriu (o voto "sim" de quem abriu entra junto, assinado em <paramref name="initiatorVote"/>).
    /// Devolve a enquete ou null (e o motivo em <paramref name="problem"/>).
    /// </summary>
    public AdminPoll? Start(SpaceGovernanceState state, ReadOnlySpan<byte> tag, Guid initiator, Guid pollId, AdminActionSpec spec, long started, int eligible,
        AdminVote initiatorVote, DateTimeOffset now, out string? problem)
    {
        problem = AdminPolls.CanStart(state, initiator, spec);
        if (problem is not null) return null;
        if (pollId == Guid.Empty || eligible < AdminPolls.MinEligible || eligible > AdminPolls.MaxEligibleVoters || eligible != AdminPolls.EligibleVoterCount(state, spec))
        { problem = eligible > AdminPolls.MaxEligibleVoters ? $"Este servidor tem gente demais para enquete ({AdminPolls.MaxEligibleVoters} no máximo)." : $"Precisa de pelo menos {AdminPolls.MinEligible} pessoas que possam votar."; return null; }
        if ((DateTimeOffset.FromUnixTimeMilliseconds(Math.Clamp(started, 0, 253402300799999)) - now).Duration() > TimeSpan.FromMinutes(2))
        { problem = "O relógio de quem abriu está muito diferente do seu."; return null; }
        if (!initiatorVote.Yes || state.KeyOf(initiator) is not { } key || !AdminPolls.VerifyVote(tag, key, pollId, spec, started, initiator, initiatorVote))
        { problem = "O voto de quem abriu não confere."; return null; }
        AdminPoll poll;
        lock (_gate)
        {
            foreach (var old in _polls.Where(p => !p.Value.IsOpen(now) && now - p.Value.Deadline > TimeSpan.FromMinutes(30)).Select(p => p.Key).ToList()) _polls.Remove(old);
            if (_polls.ContainsKey(pollId)) { problem = "Enquete repetida."; return null; }
            if (_polls.Values.Count(p => p.IsOpen(now)) >= AdminPolls.MaxOpen) { problem = "Já há enquetes demais abertas. Espere uma terminar."; return null; }
            if (_polls.Values.Any(p => p.Spec == spec && p.IsOpen(now))) { problem = "Já existe uma enquete igual aberta."; return null; }
            if (_polls.Values.Any(p => p.Spec.Target == spec.Target && p.IsOpen(now) && p.Spec.Action == spec.Action)) { problem = "Já existe uma enquete assim para essa pessoa."; return null; }
            if (_lastStart.TryGetValue(initiator, out var last) && now - last < AdminPolls.Cooldown)
            { problem = $"Espere {Math.Ceiling((AdminPolls.Cooldown - (now - last)).TotalSeconds):0} s para abrir outra enquete."; return null; }
            _lastStart[initiator] = now;
            poll = new AdminPoll(pollId, spec, initiator, started, eligible, now) { Owner = state.Owner ?? Guid.Empty };
            poll.Add(initiator, initiatorVote);
            _polls[pollId] = poll;
        }
        Changed?.Invoke(poll);
        return poll;
    }

    /// <summary>Soma um voto conferido (assinatura, permissão e chave). false: não valeu (repetido, fechada, sem permissão...).</summary>
    public bool Vote(SpaceGovernanceState state, ReadOnlySpan<byte> tag, Guid pollId, Guid voter, long started, AdminVote vote, DateTimeOffset now)
    {
        AdminPoll? poll;
        lock (_gate) poll = _polls.GetValueOrDefault(pollId);
        if (poll is null || !poll.IsOpen(now) || poll.Started != started || !AdminPolls.CanVote(state, voter, poll.Spec)) return false;
        if (state.KeyOf(voter) is not { } key || !AdminPolls.VerifyVote(tag, key, pollId, poll.Spec, started, voter, vote) || !poll.Add(voter, vote)) return false;
        Changed?.Invoke(poll);
        return true;
    }

    /// <summary>Marca a enquete como encerrada (passou e a ação foi assinada).</summary>
    public void Resolve(AdminPoll poll)
    {
        poll.Resolved = true;
        Changed?.Invoke(poll);
    }
}
