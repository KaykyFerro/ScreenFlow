# Presença, perfil, atalhos e avisos (parte 5 do redesenho)

O que existe no código desta branch (nada aqui é plano):

## Status
- Quatro status: **Disponível**, **Ausente**, **Não perturbar** e **Invisível** (`UserStatus`, em `Core/Room/UserStatus.cs`).
- A pessoa escolhe no menu do cartão do perfil (canto do menu lateral). O **Ausente por inatividade** é calculado pelo app: só quem está Disponível vira Ausente depois de N minutos sem teclado nem mouse (padrão 10; 0 desliga), e não vira se está na voz (`PresenceRules.Effective`).
- O status e a atividade vão como dois campos novos no fim do pacote de presença (`RoomPacket`, campos 8 e 9). Versões antigas ignoram os campos e continuam vendo a pessoa normalmente.
- **Invisível** aparece como desconectado para quem tem esta versão ou mais nova: a lista de pessoas a esconde, a não ser que ela esteja na voz ou ao vivo. **Limite honesto:** versões antigas não conhecem o campo e ainda a veem online, e a presença continua circulando porque voz, chat e transmissão dependem dela. A atividade nunca é enviada com o status Invisível.

## Atividade detectada
- `PresenceService` olha a cada 4 s o programa em primeiro plano e manda **só o nome do programa** (nome do produto do executável, ou o nome do arquivo). **Nunca o título da janela.**
- Só conta programa **em tela cheia** (a janela cobre o monitor inteiro, como jogos e vídeos). Navegador, gerenciador de senhas, conversa ou qualquer programa numa janela comum não aparecem: a presença vai para todo mundo das salas, inclusive desconhecidos da rede do Radmin.
- Programas do Windows e o próprio ScreenFlow são ignorados (`ActivityNames`). O nome só vale depois de aparecer duas vezes seguidas e fica por até 3 minutos se o jogo vai para segundo plano.
- Opção **"Mostrar o que estou usando"** (ligada por padrão): desligada, nada sai deste PC.

## Cartão de perfil e menu de status
- `ProfileCard.Show(anchor, ProfileCardData)` abre o cartão (foto, status, atividade, voz, ao vivo, "na sala desde", Mensagem/Assistir). `ProfileCardData.From(RoomPersonRow, …)` e `ProfileCardData.Self()` montam os dados. Já abre ao clicar em alguém da voz no menu lateral; as outras telas podem chamar o mesmo método.
- `StatusMenu` (menu do cartão do perfil) e `PresenceSettingsDialog` ("Atividade, atalhos e avisos…").
- `AvatarView.Status` desenha a bolinha de status na foto (verde, amarelo, vermelho, cinza).

## Para as outras partes consumirem
- `AppServices.Presence`: `Effective`, `Chosen`, `Detected`, `PublishedActivity`, `Summary`, `Changed`, `SetStatus(...)`, `Decide(NoticeSource)`.
- `RoomPersonRow`: `Presence`, `Activity`, `Since`, `VoiceChannel`, `LiveDescription` (o `StatusText` já inclui o status e a atividade).
- `RoomLocalState` / `RoomPresence`: `Status` e `Activity`.

## Atalhos globais
- Desligados até a pessoa ligar. Registrados pelo Windows (`RegisterHotKey`, numa janela só de mensagens): não leem o teclado. Exigem pelo menos Ctrl, Alt, Shift ou Win.
- Ações: ligar/desligar o microfone (Ctrl+Shift+M), ensurdecer (Ctrl+Shift+D) e Não perturbar (sem atalho por padrão). Combinação já usada por outro programa gera um aviso no sininho.
- **Iniciar ou parar a transmissão** (`BroadcastHotkey`, vazio por padrão): com transmissão no ar, encerra; sem, abre a tela de Transmissão e começa com o que está escolhido nela (se a tela ainda não carregou, avisa para clicar em Iniciar). Ligado na integração; não testado num PC de verdade.

## Avisos
- Não perturbar corta som, aviso na tela e notificação do Windows de mensagens diretas, mensagens de canal e "fulano começou a transmitir". As mensagens continuam chegando no chat.
- Em Configurações de presença cada tipo de aviso pode ser desligado (`NotifyDirectMessages`, `NotifyChannelMessages`, `NotifyPersonLive`). O som de mensagem segue a opção de sons que já existia.
- Ausente e Invisível ainda recebem avisos; só Não perturbar silencia (`NotificationPolicy`).

## Testes
- `tests/ScreenFlow.Tests/PresenceTests.cs`: protocolo, regras de ausência, atividade, atalhos, política de avisos e normalização das configurações.
- Autoteste (`--autoteste`, só no Windows): dois PCs de mentira trocam status e atividade e conferem que o Invisível esconde a atividade.
- **Sem teste em dois PCs reais:** a detecção do programa em primeiro plano, o tempo de inatividade e o registro dos atalhos usam o Windows e não rodam no ambiente Linux desta sessão.
