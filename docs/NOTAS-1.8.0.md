# ScreenFlow 1.8.0 (em revisão)

Notificações, chamadas privadas, revisão de segurança e de mídia/rede. **Ainda não foi lançada**: a versão estável
continua sendo a 1.7.8. O CI do Windows (build, testes, autoteste, capturas e instalador) passou, mas nada abaixo foi
testado entre PCs reais (lista no fim).

## O que mudou para quem usa

- **Central de notificações**: o sininho agora é um histórico de verdade, com não lidas, agrupamento por conversa ou canal,
  destino ao clicar (conversa, canal, Amigos, controle remoto, chamada, atualizações) e notificação nativa do Windows
  quando a janela está em segundo plano (com o balão da bandeja como reserva). Não perturbar corta som e pop-up, mas o
  aviso continua na central; só pedido de controle remoto e chamada passam, sem som. O histórico fica cifrado neste PC e
  guarda só a prévia do texto, e nem isso com "Mostrar o começo do texto" desligado. Novas opções em *Status, atividade e
  avisos*. Detalhes: [NOTIFICACOES.md](NOTIFICACOES.md).
- **Chamadas privadas** (1:1) pelo botão "Ligar" da conversa privada, com janela da chamada (Atender, Recusar, Silenciar
  toque), histórico cifrado e "ocupado" automático. **Salas privadas de voz** de até 8 pessoas, com convite por pessoa e
  remoção de quem sair. O áudio é cifrado com um segredo que só os participantes têm. Só funcionam entre quem tem uma sala
  ou servidor em comum; pela internet aberta, não. Detalhes e limites: [CHAMADAS.md](CHAMADAS.md).
- **Controle remoto mais restrito**: mouse, teclado e controle de jogo são aprovados um a um, a janela abre sem nada
  marcado, o pedido diz o que a pessoa quer, **Recusar** avisa quem pediu e bloqueia novo pedido por 60 s (desde a 1.8.3, 5 s), e a liberação
  pode ter prazo. O "controle de jogo sempre ligado" da 1.7.5 saiu. Detalhes: [CONTROLE-REMOTO.md](CONTROLE-REMOTO.md).
- **Mídia mais estável**: o controle adaptativo compara o que chegou com o que foi enviado, usa o jitter (RFC 3550) e o RTT
  de cada viewer e tem histerese (menos trocas de qualidade); o orçamento de retransmissão por viewer impede que um
  viewer ruim sature o upload; a captura perdida (janela fechada, monitor sumiu) avisa quem assiste e para, em vez de
  congelar a imagem; o áudio tenta reabrir captura e saída com espera crescente e avisa ao desistir.
- **IPv6 na mídia UDP** (dual-mode, quando o Windows suporta). O resto do app continua em IPv4. Veja [REDE.md](REDE.md).
- **Visual**: o tema padrão é a menta; o degradê e o neon da 1.7.8 continuam em todos os temas.
- **Atualizador** lê as releases de `Morfy3D/ScreenFlow` (o repositório oficial desde 07/12/2026). As releases continuam
  tendo só o instalador desktop Windows e o `.sha256`.

## Segurança

Resumo; o texto completo está em [SEGURANCA.md](SEGURANCA.md).

- **host-auth-v1**: quem transmite assina o Challenge (ECDSA P-256 com a chave do espaço) e quem assiste confere **antes**
  de mandar o PIN. Chave esperada vem da presença do espaço ou da chave guardada na última conexão (TOFU, máximo de 256
  hosts). Chave que mudou pergunta com as impressões digitais; host que parou de assinar é recusado.
- **Limites antes da autenticação**: 32 handshakes simultâneos (4 por IP), mensagens de até 16 KB antes de autenticar,
  prazo de 20 s no handshake e no máximo 2 pessoas por IP esperando aprovação.
- **Firewall**: uma regra por porta e só para o `ScreenFlow.exe`; a regra geral "ScreenFlow (aplicativo)" foi eliminada.
- **Quem assiste não precisa de regra de entrada**: o primeiro pacote da mídia sai do viewer logo depois do Welcome.
- Continua pendente: o canal de controle TCP **não é cifrado** (`control-seal-v1` é só um desenho) e o servidor embutido
  ainda não assina o handshake.

## Compatibilidade com a 1.7.x

- `ProtocolVersion` continua 1. Os campos novos são opcionais: o `Challenge` ganha `HostKey` e `HostSignature`, o `Stats`
  ganha `JitterMs`, o `ControlRequest` ganha `Scope` e a mensagem privada ganha o sinal de chamada. Quem não entende
  ignora, e uma mensagem antiga sem o campo chega com o valor padrão.
- **Host 1.7.x** não assina o Challenge: o viewer 1.8.0 trata como `Legacy` e **pergunta uma vez por sessão**, avisando que
  o PIN pode vazar. Se já guardou a chave de um host 1.8.0 e depois ele aparece sem assinar, a conexão é recusada
  (`Downgrade`). Viewer 1.7.x continua conectando em host 1.8.0.
- **Chamadas**: a 1.7.x não entende o sinal e não toca; quem liga numa 1.7.x só vê "sem resposta". Não quebra a conversa.
- **Firewall na atualização**: a instalação apaga a regra geral antiga e recria as regras por porta, com **um pedido de
  permissão do Windows**. Quem muda as portas nas Configurações tem as regras recriadas com as portas atuais. O PC servidor
  recebe também as três regras do servidor (47810 a 47812), só com a opção "Este PC é o servidor" (ou quando o servidor
  embutido liga).
- **Atualização automática**: o app 1.8.0 busca releases em `Morfy3D/ScreenFlow`. Um app 1.7.x instalado ainda consulta
  `KaykyFerro/ScreenFlow`; se o GitHub não redirecionar o repositório antigo para o novo, quem está na 1.7.x precisa baixar
  o instalador da 1.8.0 manualmente. Isso não foi verificado.
- Configurações antigas abrem sem migração; os campos novos (`TrustedHostKeys`, opções de notificação e chamadas, chave do
  histórico de notificações) entram com padrões que mantêm o comportamento anterior.
- IPv6: um host ou viewer com IPv6 dual-mode continua falando com um 1.7.x só em IPv4 (o viewer IPv4 aparece como endereço
  IPv4 mapeado). Se algo falhar, a variável `SCREENFLOW_UDP_IPV4=1` volta a mídia para IPv4.

## Falta testar em PCs reais

Os testes automáticos cobrem o Core e o CI do Windows passou; o que segue depende de Windows real com interface, de som, de
firewall ou de dois PCs.

- Notificação nativa do Windows 10 e 11 (toast, clique em `Activated`, balão de reserva) com o app **instalado** (precisa
  do atalho com o AUMID), com a janela minimizada, na bandeja e com outro programa em tela cheia.
- Chamada 1:1 entre dois PCs: toque, janela, microfone, atender e recusar, reconexão, voz cifrada pela sala aberta e por
  servidor; sala privada de voz com 3 ou mais pessoas e remoção de alguém.
- Handshake `host-auth-v1` entre dois PCs: primeira conexão (TOFU), chave conhecida, troca de chave, e 1.8.0 contra 1.7.x
  nos dois sentidos.
- Instalação por cima de uma 1.7.x: o pedido do UAC, a regra geral sumindo, regras por porta, PC servidor, desinstalação e
  portas alteradas nas Configurações.
- Viewer sem regra de entrada: confirmar que a mídia chega só com o firewall padrão do Windows e a sonda logo após o Welcome.
- Controle remoto: pedido, recusa e bloqueio de 60 s, prazo, tecla de pânico, controle de jogo, mouse com duas pessoas.
- Mídia em rede de verdade (Radmin, Tailscale, Wi-Fi): o controle adaptativo (limiares calibrados só em simulação),
  retransmissão por viewer, IPv6 dual-mode (sem IPv6 nos testes da nuvem) e viewer IPv4 contra host IPv6.
- Captura perdida (fechar a janela transmitida, desligar o monitor) e áudio com dispositivo que some (Bluetooth).
- Atualizador contra uma release real do `Morfy3D/ScreenFlow`.
