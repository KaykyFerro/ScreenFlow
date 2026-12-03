# Controle remoto do PC (1.6.0)

Quem transmite pode deixar uma pessoa que assiste mexer no PC dele: mouse, teclado e um controle de jogo virtual
(ex.: os dois jogam o mesmo jogo, cada um com o seu controle).

## Regras de segurança
- Nada vem ligado. Só quem transmite libera, na janela **Controle remoto** (botão no cartão "Quem está assistindo"),
  escolhendo a pessoa e o que vale (mouse, teclado, controle). Quem assiste só pode *pedir*.
- Corta na hora: botão **Cortar**/**Cortar tudo agora** ou a tecla de pânico global **Ctrl+Alt+F12** (vale com jogo em
  tela cheia). Cortar solta tudo que estava pressionado. O controle também cai quando a pessoa sai ou a transmissão acaba.
- Os eventos vão **selados** (AES-GCM, chave HKDF derivada da chave da sessão, número crescente: sem repetição nem
  adulteração) no canal de controle. Só passam pela `RemoteInputGate`: respeita o que foi liberado, limite de ritmo,
  bloqueia teclas Windows/suspender, ignora soltar tecla que não foi pressionada.
- Só conexões diretas (Radmin/Tailscale/LAN). Por servidor ScreenFlow o controle não existe (a chave da sessão é outra).
- O código virtual da tecla vira código de varredura no host; o número que veio da rede nunca é usado como veio.
- Não alcança janelas de administrador, UAC nem a tela de bloqueio (limite do Windows para apps comuns).
- **O mouse fica preso no que está sendo transmitido**: a posição sobre o vídeo vira a posição no monitor, na janela ou
  no recorte transmitido (`RemoteInputArea`, `SendInput` com `MOUSEEVENTF_VIRTUALDESK`). Antes ela caía no monitor
  principal: transmitindo o segundo monitor ou uma janela, o clique ia parar num lugar que quem controla não via. Com a
  janela minimizada (ou na câmera/festa), mouse e cliques não valem; o teclado vai para a janela em foco, como sempre.
- O cargo é conferido a cada pacote: quem é expulso ou perde "Pedir controle remoto" perde o controle na hora (as teclas
  presas são soltas). Quem é expulso também sai da transmissão só para membros.
- A janela **Controle remoto** mostra o IP de cada pessoa e se a identidade foi conferida (transmissão só para membros).
  Fora disso, o nome é o que a pessoa digitou: confira quem é antes de liberar.
- Teclado liberado é controle do PC: bloquear a tecla Windows evita acidentes, não é uma barreira (Ctrl+Esc, Alt+Tab,
  atalhos de programas continuam). Libere só para quem você confia.

## Controle de jogo virtual
Usa o driver **ViGEmBus** (Nefarius). Ele foi aposentado pelo autor em 2023 e segue funcionando, sem atualizações; o
código fica atrás de `IVirtualPadFactory` para trocar de driver. Na primeira vez que o host libera um controle, o
ScreenFlow avisa, baixa do GitHub oficial do autor (HTTPS), confere se o arquivo é exatamente o oficial (tamanho e
SHA-256 fixos no código) e a assinatura digital (signatário exato "Nefarius Software Solutions e.U."), e instala pedindo
permissão de administrador. O arquivo fica travado (ninguém escreve nem apaga) da conferência até o instalador terminar,
para outro programa não trocá-lo e ganhar o administrador no lugar dele. O controle de quem assiste (XInput) vira um controle de Xbox 360 no PC do host.

## Quem assiste
Botão do controle no player: pede o controle; quando o host libera, o mesmo botão liga a captura (mouse sobre o vídeo,
teclado e controle). Sai com **Ctrl+Alt+Home**, ao tirar o player da frente ou quando o host corta. Enquanto controla,
o teclado e os cliques sobre o vídeo não chegam ao PC de quem assiste.

## Integração com cargos
Em transmissões só para membros de um servidor, só quem tem a permissão `RequestRemoteControl` ("Pedir controle remoto")
consegue pedir ou ser liberado (`SpaceRemoteControlAuthority`, ligado a `IRemoteControlAuthority`). Ter a permissão não liga
nada: quem transmite continua sendo quem libera. Fora de servidores, qualquer um pode pedir e o host decide.

## Não testado sem dois PCs
Injeção real (SendInput), ViGEm, instalação do driver, ganchos de teclado/mouse, XInput, tecla de pânico, jogos reais.
Os testes automatizados cobrem protocolo, selo, porta de entrada e o host com injetor/controle falsos.
