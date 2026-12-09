# Central de notificações

Desde a 1.8.0 o sininho da barra superior é uma central de verdade: um histórico de tudo que avisou, com não lidas,
agrupamento, destino ao clicar e notificação do Windows quando a janela não está na frente.

## Como funciona

- **`NotificationCenter`** (`ScreenFlow.Core/Notifications`) guarda os avisos (`NotificationRecord`), de qualquer thread.
  - Dedupe: dois avisos com o mesmo `Id` de origem são o mesmo aviso (o repetido é ignorado, mesmo depois de agrupado).
  - Agrupamento: avisos com a mesma `GroupKey` (uma conversa, um canal) enquanto a entrada anterior está **não lida**
    viram uma entrada só, com contador (`Count`) e a prévia/hora da mais recente. Depois de lida, a próxima começa outra.
  - Não lidas: `UnreadCount` (soma dos contadores), `UnreadEntries` e `UnreadFor(destino)`.
  - `MarkRead`, `MarkReadByTarget`, `MarkAllRead`, `Remove`, `Clear`, `Resolve`.
  - Limite de 500 entradas; saem as mais antigas, **nunca** um pedido crítico ainda pendente. `Clear()` também preserva
    os pendentes.
- **Limite de som e pop-up** (`PopupLimiter`: som 2 s, pop-up 3 s, notificação do Windows 10 s) só decide se toca/aparece
  agora. O registro **sempre** entra na central e conta nas não lidas. Pedidos críticos nunca são limitados.
- **Política** (`NotificationPolicy.Decide`): Não perturbar corta som e pop-up de tudo, mas o aviso continua na central.
  Exceção: **pedido de controle remoto e chamada** passam pelo Não perturbar de forma discreta (sem som, `Quiet`), porque
  quem pediu espera resposta. Fora do Não perturbar, as opções de cada tipo valem para som e pop-up; uma **menção** avisa
  mesmo com "mensagens dos canais" desligado (foi dirigida a você). Canal silenciado ou "só menções" continua cortando antes
  do evento (`ChannelNotifications.Counts`), então nem entra na central.
- Opções em *Status, atividade e avisos*: mensagens diretas, canais, transmissões, pedidos de amizade, mostrar prévia do
  texto, e sons de mensagens/menções, amizade e pedido de controle/chamada.

## Tipos

DM, mensagem de canal, menção, pedido e aceite de amizade, pedido de controle remoto (crítico), chamada recebida
(crítico), chamada perdida, pessoa ao vivo, arquivo baixado, atualização e sistema (firewall, rede, informações).
Atualização e sistema são do momento: ficam só na sessão, não vão para o disco.

## Destinos (`MainWindow.OpenNotice`)

DM abre a conversa; canal/menção abre o canal; amizade abre Amigos (Pendente; aceite abre Disponíveis); controle remoto
abre a janela do controle remoto; chamada abre a chamada; atualização abre Atualizações. Todos marcam como lido; abrir a
conversa/canal (por qualquer caminho) também lê as notificações dele. Avisos com botão próprio (Assistir, Mostrar na pasta,
Configurações) executam a ação (válida só na sessão).

## Para o controle remoto e a chamada

```csharp
string Notifications.PostRemoteControlRequest(string requestId, string requesterName, Guid? requesterId = null, string? detail = null);
void   Notifications.ResolveRemoteControlRequest(string requestId, string? outcome = null);
string Notifications.PostIncomingCall(string callId, string callerName, Guid? callerId = null, string? detail = null);
void   Notifications.ResolveIncomingCall(string callId, bool missed = false, string? callerName = null, Guid? callerId = null);
```

Podem ser chamados de qualquer thread. Ao resolver (atendida, negada, cancelada, expirada) o pedido deixa de ser pendente.
Com `missed: true` entra também "Chamada perdida" (discreta, sem som).

## Persistência e privacidade

`%LOCALAPPDATA%\ScreenFlow\notificacoes.history`, cifrado (AES-256-GCM, `EncryptedHistory`) com a chave
`NotificationHistoryKey` (protegida pelo Windows, como as outras). Gravação com arquivo temporário e troca, no máximo uma
vez a cada 1,5 s e ao fechar. Só a **prévia** do texto é guardada (até 240 caracteres), nunca a mensagem. Com "Mostrar o
começo do texto" desligado, nem a prévia: o aviso só diz quem mandou (isso vale para central, pop-up, balão e notificação do
Windows). Arquivo corrompido, cortado ou de outra chave nunca derruba o app: o que não abre é ignorado. Pedidos críticos de
uma sessão anterior voltam como resolvidos.

## Segundo plano

- Janela escondida, minimizada ou sem foco: notificação nativa (`ToastNotificationManager`, sem pacote) com o
  AppUserModelID `Morfy3D.ScreenFlow`, definido no processo (`SetCurrentProcessExplicitAppUserModelID`) e no atalho do Menu
  Iniciar criado pelo instalador. O clique chega pelo evento `Activated` (app rodando) e chama `OpenNotice`. O som é o do
  próprio app (o do Windows vai mudo, sem tocar duas vezes).
- Se o toast não puder aparecer (sem atalho/AUMID, notificações desligadas, erro), cai para o balão da bandeja, com registro
  no log. O balão agora guarda o registro: se o anterior ainda não foi clicado, ou o aviso é um grupo, o clique abre a
  central em vez de perder a ação.
- Outro programa em tela cheia (jogo, vídeo): sem pop-up nem balão; ficam o sininho e a dica da bandeja (só pedido crítico
  aparece, sem som). Com o player do ScreenFlow em tela cheia, só o aviso discreto dentro da janela.
- Com a janela ativa e já na conversa/canal, nada é avisado nem registrado (a bolinha do canal já avisa).
- Badge: contador no sininho e linha "N notificações não lidas" na dica da bandeja. O app não tem selo na barra de tarefas
  (não existe esse mecanismo hoje), então não foi inventado.

## Limitações e o que só vale validar no Windows real

- A notificação nativa precisa do atalho do instalador com o AUMID; rodando direto da pasta de build (sem instalar) o
  Windows pode não mostrar o toast, e o balão assume. Foco assistido/Não incomodar do Windows podem esconder o toast.
- Toast no Windows 10/11, clique em `Activated`, fallback para o balão, ícones (Segoe MDL2) e o visual do painel foram
  escritos e compilados, mas só testados em Windows real. Os testes automáticos (Linux) cobrem o Core: dedupe, agrupamento,
  não lidas, limite, críticas, persistência cifrada, arquivo corrompido, política e o AUMID no instalador.
- Mensagens recebidas com o chat de canais em primeiro plano não são registradas (a bolinha do canal já avisa).
- As ações dos avisos antigos e de "ao vivo"/"arquivo" valem só na sessão; depois de reabrir o app o aviso abre o ScreenFlow.
