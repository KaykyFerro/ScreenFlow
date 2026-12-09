# Relatório de implementação: ScreenFlow 1.8.0

Branch `claude/project-thread-myzxt9`, PR [#51](https://github.com/Morfy3D/ScreenFlow/pull/51) em rascunho. Base: `main` na
1.7.8 (`8e99340`). Sem merge e sem release: quem decide é o dono do repositório.

## Como o trabalho foi feito

1. **Investigação** (só leitura, em paralelo): segurança (Opus, esforço alto), mídia e rede (Sonnet, alto), notificações e
   chamadas (Sonnet, alto). Cada achado foi conferido no código, com arquivo e linha.
2. **Implementação** em quatro frentes independentes, cada uma no seu `git worktree` para ninguém editar o mesmo arquivo ao
   mesmo tempo: segurança (Opus, alto), mídia e rede (Sonnet, alto), central de notificações (Sonnet, médio) e chamadas privadas
   (Sonnet, médio). Depois, a integração (pedido de controle remoto e chamada na central, versão 1.8.0).
3. **Revisão final independente** do programa inteiro (Opus, alto): 11 achados de correção e 6 de otimização. Os que valiam
   foram corrigidos e medidos (seção D).
4. **Documentação e CI** (Sonnet, médio).

## Mapa dos fluxos de dados

Está em [ARCHITECTURE.md](./ARCHITECTURE.md) ("Fluxos de dados da 1.8.0"): captura → GPU → encoder → pacotes/FEC → pacer →
UDP → remontagem → decoder → tela; áudio; sala UDP 47802 (presença, chat, voz, mensagens diretas); chamadas privadas;
notificações; controle remoto.

## A. Correções (problemas confirmados no código)

| Problema | Onde estava | O que foi feito |
|----------|-------------|-----------------|
| Regra de firewall "ScreenFlow (aplicativo)" liberava entrada em qualquer porta para o exe | `FirewallManager.cs`, `installer/ScreenFlow.iss` | Uma regra por porta; as do servidor (47810-47812) só no PC que hospeda; a regra geral antiga e as de portas personalizadas antigas do próprio exe são apagadas; desinstalação remove tudo. `FirewallRules` (Core) |
| Controle de jogo liberado sem o host aprovar (1.7.5) | `HostSession.AllowGamepad`, `RemoteControlHost.Grant` (`scope |= Gamepad`) | Mouse, teclado e controle de jogo aprovados um a um; nada vem marcado |
| Pedido de controle sem recusa, sem prazo e sem histórico | `RemoteControlService` | Recusar (bloqueia 60 s), pedido expira em 2 min, liberação com prazo opcional (conferido também na entrada), histórico de concessões/recusas/cortes |
| Pedido de controle só aparecia se a tela de transmitir já tivesse sido aberta | `TransmitPage` (criada preguiçosamente) | Aviso crítico na janela principal, em qualquer página, minimizada ou na bandeja |
| Quem transmite não provava identidade (MITM e quebra do PIN fora da rede) | `SessionCrypto`, `ViewerSession` | `host-auth-v1`: o Challenge vai assinado com a chave persistente; quem assiste confere antes do PIN, com TOFU |
| Sem limite de conexões antes da autenticação | `HostSession.AcceptLoopAsync`, `StreamRelay`, `ControlFraming.ReadAsync` | `ConnectionGate` (32 no total, 4 por IP), 16 KB antes de autenticar, prazo do handshake, 2 pedidos de entrada por IP, `_failures` com teto |
| Janela/monitor transmitido sumia e a captura era recriada para sempre, com a imagem congelada | `WgcCapture.cs`, `HostSession` | `ICaptureSource.Lost`, `CaptureRecoveryPolicy`; desiste, avisa quem assiste e encerra no app |
| `Dispose` da captura WGC concorrente com o callback | `WgcCapture.cs`, `DxgiDuplicationCapture.cs` | Lock no callback e no `Dispose`, handlers removidos, construtor sem vazamento, `ReleaseFrame` em `finally` |
| NACK sem limite (um viewer roubava a banda dos outros) e exceção no pacer derrubava o processo | `HostSession.Pacing.cs`, `SendPacing.cs` | Orçamento de retransmissão por viewer, teto da fila urgente, retransmissão com ritmo (até 3×), exceção tratada por pacote |
| Bitrate adaptativo ignorava `ReceivedKbps` e não tinha jitter | `AdaptiveBitrateController.cs` | Recebido × enviado, jitter RFC 3550, RTT por viewer, amostras velhas descartadas, histerese com backoff, pausa durante o teste de banda |
| `Count` forjado de 65.535 e saltos de FrameId travavam o viewer | `FrameReassembler.cs`, `MediaPacket.cs` | Limites e ressincronização |
| Áudio ficava mudo para sempre se reabrir o dispositivo falhasse | `AudioPipeline.cs` | Retentativa 1, 2, 5, 10 s e aviso ao desistir |
| README dizia v1.7.7 com a main na 1.7.8; links para o repositório antigo; atualizador lendo `KaykyFerro/ScreenFlow` | `README.md`, `AppInfo.cs`, instalador | v1.7.8, links e atualizador em `Morfy3D/ScreenFlow` |

Achados da revisão final, todos corrigidos: nonce da cifra de chamada repetido depois de religar a voz (e a chamada caindo na
troca de microfone); chave de presença não autenticada sobrepondo a chave fixada (TOFU); host sem assinatura para pessoa com
chave fixada; prazo do handshake cortando quem digitava o PIN; teste de banda derrubando a qualidade; limite de 4.096 pacotes
por frame; regra de porta personalizada antiga; prazo da liberação só no Tick; pedidos juntados pelo nome digitado; texto de DM
no banco de notificações do Windows.

## B. Funcionalidades

- **Central de notificações** ([NOTIFICACOES.md](./NOTIFICACOES.md)): histórico cifrado (AES-GCM, chave protegida pelo
  Windows), tipos (mensagem direta, canal, menção, amizade, pedido de controle, chamada, chamada perdida, ao vivo, arquivo,
  atualização), agrupamento por conversa, não lidas, marcar lida, remover, limpar, preferências por tipo e de prévia, Não
  perturbar (críticos passam sem som). Notificação nativa do Windows em segundo plano (AUMID `Morfy3D.ScreenFlow` no atalho do
  instalador) com reserva no balão da bandeja; em tela cheia só o aviso discreto. O limite de pop-ups não apaga nada do
  histórico.
- **Pedidos de controle remoto na central**: nome, o que pediu, IP e se a identidade foi conferida; clicar só abre a janela do
  controle remoto (nada é liberado pelo aviso); o aviso deixa de ser pendente quando é liberado, recusado, expira ou a pessoa sai.
- **Chamadas privadas 1:1 e salas privadas de voz** ([CHAMADAS.md](./CHAMADAS.md)): ligar pela conversa, tocar, atender,
  recusar, cancelar, ocupado, sem resposta, reconexão, duração, silenciar toque, histórico; sala privada com convite de uso
  único (até 8 pessoas), remover alguém troca o segredo. Sinalização efêmera dentro da mensagem direta (cifrada por par); áudio
  cifrado por chamada num canal de voz oculto.
- **IPv6** no caminho de mídia UDP (socket dual-mode).

## C. Segurança

Detalhes em [SEGURANCA.md](./SEGURANCA.md). Limitações que continuam (documentadas, não escondidas):

- O canal de controle TCP continua sem cifra depois do handshake (mídia, entrada remota e provas são cifradas). Desenho previsto:
  `control-seal-v1`.
- O servidor ScreenFlow embutido não assina o handshake: quem assiste pelo servidor depende da senha dele.
- Primeiro contato aceito por TOFU (ou host 1.7.x, que pergunta) ainda permite quebrar o PIN fora da rede; só um PAKE resolveria.
- Chamadas: é ponta a ponta entre os participantes só se a chave do par foi conferida (TOFU no chat privado); metadados e nível
  de voz ficam em claro; numa sala com 3+ pessoas todos têm o mesmo segredo (um participante pode forjar o áudio de outro).

## D. Desempenho

Em [OPTIMIZATION-REPORT.md](./OPTIMIZATION-REPORT.md), com antes e depois. Os principais: frame remontado sem LOH (138 coletas
gen2 → 0 em 3.600 frames 4K), remontagem 2.270 → 1.105 B por pacote, NACK de 319,5 MB → 3,4 MB em 5 s, retransmissão de
~370 Mbps em rajada → 60 Mbps (3× o ritmo), controle adaptativo com 174 → 24 trocas de qualidade em 600 s num link limitado.

## E. Testes

- Linux (esta sessão): `dotnet build ScreenFlow.sln -c Release` sem erros nem avisos; `dotnet test tests/ScreenFlow.Tests -c Release`:
  **1.272 testes, 0 falhas** (eram 1.084 na main). Testes novos: segurança (`FirewallRulesTests`, `RemoteControlRequestsTests`,
  `ConnectionSecurityTests`, `HostAuthTests`), mídia (`CaptureRecoveryTests`, `RetransmitBudgetTests`, `AdaptiveNetworkTests`,
  `FrameReassemblerLimitsTests`, `MediaEndpointsTests`, `RetryBackoffTests`), notificações (`NotificationCenterTests`),
  chamadas (`CallTests`, `DirectMessageTests.Calls`) e revisão final (`ReviewFixesTests`).
- CI Windows (`windows-build.yml`): build, todos os testes (inclusive `ScreenFlow.WindowsTests`), `--diagnostico`, `--autoteste`
  (festa de música, sala da rede, som por app, controle do PC, identidade do host), capturas de todas as telas e o instalador.
  Resultado do último commit no PR.

## F. Ambiente

| Situação | O quê |
|----------|-------|
| Testado e aprovado | Lógica em `ScreenFlow.Core` (1.272 testes em Linux); build da solução inteira (WPF incluído) em Linux; no CI Windows: build, testes, autoteste, capturas e instalador |
| Compilado, não executado | Janelas novas (central, chamada, identidade do host, controle remoto), toast nativo, ciclo de vida do WGC/DXGI |
| Testado parcialmente | IPv6: só as funções puras (este Linux não tem IPv6); regras de firewall: só o texto do script |
| Bloqueado pelo ambiente | netsh/UAC de verdade, instalador rodando, notificação nativa aparecendo |
| Depende de infraestrutura externa | Chamar pela internet sem sala ou servidor em comum (sinalização/rendezvous, STUN/ICE, TURN) |
| Depende de teste físico | Captura e 4K/165 FPS com GPU real; WASAPI e troca de dispositivo; chamadas e voz cifrada entre dois PCs; Radmin/Tailscale com IPv6; calibração do controle adaptativo em rede real |

## G. Infraestrutura externa

Nada novo foi inventado. Para ligar pela internet sem sala em comum faltam: um serviço de sinalização/rendezvous, STUN/ICE,
TURN como reserva e autenticação/presença global (`ICallSignaling` é o ponto de troca; ver [CHAMADAS.md](./CHAMADAS.md)).
Nenhuma credencial é necessária para o que foi entregue.

## H. Arquivos importantes

- Segurança: `Core/Network/FirewallRules.cs`, `Core/Network/ConnectionGate.cs`, `Core/Security/HostAuth.cs`,
  `Core/Control/RemoteControlRequests.cs`, `Infrastructure/Session/HostSession.Security.cs`, `App/Services/HostKeyStore.cs`,
  `App/Windows/HostIdentityDialog.cs`.
- Mídia: `Core/Media/CaptureRecovery.cs`, `JitterEstimator.cs`, `LinkAggregator.cs`, `RetryBackoff.cs`,
  `Core/Protocol/RetransmitBudget.cs`, `MediaEndpoints.cs`, `FrameReassembler.cs`, `SendPacing.cs`.
- Notificações: `Core/Notifications/*`, `App/Services/Notifications.cs`, `App/Services/NativeToast.cs`,
  `App/MainWindow.Notices.cs`, `App/MainWindow.CriticalNotices.cs`.
- Chamadas: `Core/Room/CallSignal.cs`, `CallStateMachine.cs`, `CallController.cs`, `CallMedia.cs`, `DirectCallSignaling.cs`,
  `App/Services/CallService.cs`, `App/Windows/CallWindow.cs`, `App/MainWindow.Calls.cs`, `App/Pages/ChatPage.Calls.cs`.

## I. Pendências reais

- Cifrar o canal de controle TCP (`control-seal-v1`) e fazer o servidor embutido assinar o handshake.
- IPv6 na sala UDP, na descoberta e nos listeners TCP.
- Chamadas pela internet (infraestrutura externa, seção G).
- Quem está na 1.7.x consulta `KaykyFerro/ScreenFlow` para atualizar: se o GitHub não redirecionar o repositório antigo para
  `Morfy3D/ScreenFlow`, essas pessoas precisam baixar a 1.8.0 à mão uma vez. Não deu para conferir daqui.
- `--diagnostico` ainda não mostra as portas do servidor nem se a mídia está em IPv6.
- Oportunidades de otimização listadas em [OPTIMIZATION-REPORT.md](./OPTIMIZATION-REPORT.md).
- Todos os testes físicos da seção F.

## J. GitHub

Branch `claude/project-thread-myzxt9`; PR [#51](https://github.com/Morfy3D/ScreenFlow/pull/51) em rascunho, sem merge e sem
release. A `main` não foi alterada. O estado do CI de cada commit aparece no PR.
