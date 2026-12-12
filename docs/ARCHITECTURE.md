# Arquitetura

## Projetos

| Projeto | Alvo | Conteúdo |
|---|---|---|
| `ScreenFlow.Core` | `net10.0` (testável em qualquer SO) | Protocolo (cabeçalho UDP, FEC, remontagem, NACK, mensagens de controle, regras dos controles de quem assiste), protocolo e estado da sala da rede (presença, chat, histórico, arquivos e downloads), arquivos da sala guardados no PC, criptografia, perfis de qualidade, controle adaptativo, configuração automática, regras do som do PC por app, nomes dos apps de mídia, link do instalador do Radmin, configurações, leitura de releases, log |
| `ScreenFlow.Infrastructure` | `net10.0-windows10.0.26100.0` | Captura de tela (WGC/DXGI) e de câmera (Windows.Media.Capture), conversão de cor na GPU, encoder/decoder FFmpeg, desenho do vídeo na GPU (D3D11), áudio WASAPI/Opus (com o loopback por processo), controles de mídia do Windows, sala da rede (chat, voz e arquivos), sessões host/viewer, Radmin (e o instalador dele), firewall, descoberta, hardware, atualização |
| `ScreenFlow.App` | WPF, gera `ScreenFlow.exe` | Tema escuro/claro, menu lateral com o painel da voz e o seu perfil, telas (Visão geral, Transmissão, Assistir, Chat da rede, Monitoramento, Configurações, Atualizações), fotos e imagens (abrir, virar, diminuir), sininho de avisos, ícone na bandeja, player, telemetria, `--diagnostico`, `--autoteste`, `--capturas` |
| `ScreenFlow.Server` | `net10.0`, gera `screenflow-servidor` (Linux x64/arm64 e Windows) | O programa do servidor ScreenFlow (1.4.1): opções da linha de comando e das variáveis `SCREENFLOW_*`, resumo no console e desligar com calma no Ctrl+C ou no `systemctl stop`. O servidor em si fica no Core (`Core/Server`), e o app usa o mesmo código no "Este PC é o servidor" |
| `ScreenFlow.Rendezvous` | `net10.0` (ASP.NET Core), gera `screenflow-rendezvous` | Servidor de sinalização do P2P da rede privada (WebSocket `/v1`, `/health`, `/metrics`) e credenciais TURN temporárias. Imagem Docker e compose com Caddy e coturn em `deploy/rendezvous` (ver [REDE-PRIVADA-SERVIDOR.md](REDE-PRIVADA-SERVIDOR.md)) |
| `ScreenFlow.NetBench` | `net10.0`, gera `screenflow-netbench` | Mede um caminho P2P real (RTT, jitter, perda, vazão) com o mesmo ICE da rede privada |
| `ScreenFlow.Tests` | xUnit | Testes do Core (com o servidor de ponta a ponta no 127.0.0.1) |
| `ScreenFlow.WindowsTests` | xUnit, `net10.0-windows` | Testes do que só existe no Windows (mixer, sons do app, ruído, clipes). Só rodam no Windows (veja [TESTES.md](TESTES.md)) |

## Pipeline de vídeo (host)

```
Windows.Graphics.Capture / DXGI Duplication / câmera (MediaFrameReader)
        │  textura BGRA (GPU)
        ▼
D3D11 Video Processor ── escala + BGRA→NV12 BT.709 (GPU)
        │  textura NV12 (GPU)
        ▼
FFmpeg encoder ── NVENC/AMF: textura D3D11 direto (zero-copy)
        │          QSV/OpenH264: staging NV12 → CPU
        │  pacote H.264/HEVC/AV1
        ▼
Packetizer ── pedaços de 1150 bytes + 1 paridade XOR a cada N
        │
        ├─► viewer 1: AES-GCM (chave própria) → UDP 47800
        ├─► viewer 2: ...
        └─► viewer N
```

A captura (e a câmera) e o encoder só rodam quando há alguém assistindo. Com a tela parada, um frame é reenviado a cada 100 ms para manter o intra-refresh. A câmera usa o formato que ela suporta mais perto da qualidade escolhida, e o Windows entrega o frame já em BGRA.

Desde a 1.1.1 os pacotes de cada frame saem espalhados no tempo (no mínimo 30 Mbps ou 3 vezes o bitrate somado, com prazo de 50 ms por frame), e as retransmissões passam na frente. Para viewers 1.1.1 a paridade é **espalhada**: o grupo g junta os pacotes g, g + G, g + 2G..., então uma rajada de perdas cai em grupos diferentes e cada grupo recupera o seu pacote.

### Qualidade trocada ao vivo e qualidade fixa (1.1.1)

A resolução, o FPS e a qualidade fixa podem mudar com a transmissão no ar (na Transmissão ou salvando nas Configurações). O host troca as opções da sessão, renegocia o perfil com quem está assistindo e o pipeline recria o encoder com um keyframe; a captura só é recriada quando o FPS sobe (o Windows.Graphics.Capture limita o ritmo na criação) ou quando muda o formato da câmera. Com **Qualidade fixa**, o controle adaptativo fica desligado: a qualidade não baixa sozinha quando a rede aperta.

### Câmera junto com a tela (1.1.0)

No modo tela, a câmera pode ir junto como uma **segunda faixa de vídeo**: device D3D11, captura e encoder próprios, no mesmo codec da tela e num tamanho de quadrinho (até 720p). Os pacotes têm tipos próprios (`CameraVideo` e `CameraFec`), com FEC, NACK e pedido de keyframe separados, então a tela nunca espera a câmera. Se a câmera falhar (em uso por outro app, desligada, bloqueada pela privacidade do Windows), a tela continua e a câmera tenta de novo com espera crescente. O viewer tem um decoder só para a câmera e desenha o quadrinho no canto pela CPU (é pequeno). O host só manda a câmera para quem avisou no `hello` que sabe mostrá-la (`camera-overlay`), então um viewer 1.0.x vê só a tela.

## Pipeline do viewer

```
UDP → AES-GCM → FrameReassembler (FEC, NACK quando o frame para de chegar, prazo de 120 a 500 ms pelo RTT)
   → fila de 8 frames → FFmpeg D3D11VA (textura NV12 na GPU)
   → D3D11 Video Processor (NV12→RGB e escala) → swapchain flip com tearing na janela do player
     (reserva: NV12→BGRA na CPU → WriteableBitmap, quando a GPU falha ou a opção está desligada)
UDP áudio → Opus → WASAPI (tela/câmera: buffer que começa em 25 ms e só cresce até 90 ms se o som falhar)
```

O decoder é criado no mesmo device D3D11 do presenter, então o frame não é copiado entre devices nem passa pela CPU. Como o WPF não desenha por cima de uma janela nativa, a barra de controles e as estatísticas ficam em janelas transparentes sobrepostas ao player.

## Festa de música (só áudio)

- O host não liga captura nem encoder de vídeo e pula a negociação de codec, então entra até quem não tem decoder de vídeo.
- Opus 48 kHz estéreo com quadros de 10 ms (20 ms até a 1.1.0), modo "audio" e VBR restrito, de 128 a 320 kbps (acima disso o pacote passa do MTU do Radmin).
- Cada pacote leva o quadro atual e o anterior: uma perda isolada é recuperada sem buraco no som.
- O viewer começa com 40 ms de buffer e só aumenta (até 160 ms) se o som falhar, com correção suave do atraso e do relógio. O player mostra o espectro do som decodificado.
- **Um app só** (1.1.1): em "O que toca na festa" dá para escolher um app (o Spotify, por exemplo). Aí vai só o som dele, capturado pelo loopback por processo ("só este processo e os filhos"). Quem decide os processos é o `AppAudioPlan.ChooseOnly`: o executável escolhido, nunca o ScreenFlow nem os ancestrais dele.
- A descoberta anuncia o modo (tela, câmera ou festa), e a tela Assistir mostra cada sessão com o modo.

## Som do PC

O som do PC é capturado por WASAPI e vira Opus 48 kHz estéreo. Desde a 1.1.0 ele é separado por app (Windows 10 2004 ou mais novo), para que a voz da rede, os avisos e qualquer som que o próprio ScreenFlow toca não voltem para quem assiste:

- **Sem apps escolhidos**: uma captura de loopback por processo (`ActivateAudioInterfaceAsync` no dispositivo virtual `VAD\Process_Loopback`) no modo "tudo menos a árvore do ScreenFlow".
- **Com apps escolhidos** (Spotify, Discord...): o Windows só tira uma árvore de processos por captura, então cada app que tem sessão de som é capturado separado ("só este processo e os filhos") e a mistura é feita no ScreenFlow. Quem decide quais processos capturar é o `AppAudioPlan` (no Core, com testes): o ScreenFlow e os apps escolhidos nunca entram; os ancestrais deles também não (capturar a árvore do Explorer traria o som deles junto); e um processo cujo ancestral já entra fica de fora, para não dobrar o volume. A lista é revista a cada segundo. O ritmo da mistura vem de uma captura "tudo menos o ScreenFlow", e cada app tem uma fila com 20 ms de folga e no máximo 120 ms guardados.
- **Reserva**: se o Windows não deixar separar, vai o loopback normal da saída padrão (todo o som do PC) e a tela Transmissão avisa.

A escolha dos apps vale na hora, durante a transmissão. Os apps são identificados pelo nome do executável, então um app que toca por outro processo com outro nome (o `steamwebhelper` do Steam, por exemplo) aparece separado na lista.

## Controles de mídia (1.1.1)

Transmitindo uma janela, ou a festa de um app só, a tela Transmissão mostra a música ou o vídeo desse app pelos controles de mídia do Windows (`GlobalSystemMediaTransportControlsSessionManager`, os mesmos das teclas de mídia): capa, título, artista, tempo e os botões voltar, pausar e pular, além da barra para mudar o tempo quando o app deixa. O app de mídia é ligado ao executável da janela ou da festa pelo `MediaApps` (no Core, com testes: "Spotify.exe", "Chrome", ids da Microsoft Store e os ids em hash do Firefox). Sem um app ligado, aparece o que as teclas de mídia controlariam. A lista é relida quando um app avisa que mudou e a cada 2 segundos; entre os avisos o tempo anda com o relógio.

## Controles de quem assiste (1.2.0)

Pelo player, quem assiste troca a qualidade, controla a música ou o vídeo e tira apps do som. Tudo vale para a transmissão inteira, como se quem transmite tivesse feito, e a tela Transmissão mostra um aviso com o nome de quem pediu.

- **Quem entende**: o viewer anuncia `remote-control` no `hello` e o host anuncia `remote-control` no `welcome`. Só entre os dois as mensagens novas passam; um viewer ou um host 1.1.x continua conectando como antes e não vê nada disso.
- **Host → viewer**: `remote` (o que dá para fazer, as resoluções e os FPS oferecidos, ou os pares da câmera, e a qualidade de agora), `media` (app, título, artista, tocando ou não, tempo, duração, o que o app deixa fazer e a capa num JPEG de até 160 px) e `apps` (os apps com som no PC, sem ícones, relidos a cada 6 s enquanto há alguém com os controles).
- **Viewer → host**: `setquality`, `mediacmd` (voltar, pausar, pular, ir para um ponto) e `setapps` (a lista inteira de apps que ficam fora).
- **O host confere tudo**: o `RemoteControl` (no Core, com testes) só aceita uma qualidade da lista oferecida, um comando que o app deixa e um ponto dentro da música, e cada pessoa tem um `RequestLimiter` (8 pedidos seguidos e depois 2 por segundo). O que passa é aplicado na tela Transmissão pelos mesmos caminhos dos botões de quem transmite: `ChangeQuality`, os controles de mídia do Windows e a lista de apps tirados. Quem assiste só mexe nos apps da lista publicada; um app que quem transmite tirou e não está na lista continua fora.
- **Privacidade**: a música só vai para quem assiste se o som dela vai junto. Um app tirado do som, ou fora da festa de um app só, não aparece e não é controlado.
- **Pouco tráfego**: a mídia é mandada de novo só quando muda a música ou o estado, quando a posição foge do relógio por mais de 2 s (alguém mudou o ponto) ou a cada 15 s; entre uma e outra o player anda o tempo sozinho. Os textos são cortados em 160 caracteres e a capa em 64 KB. Quem entra recebe o estado de agora, com o tempo já adiantado.
- **Desligar**: com **Quem assiste pode mexer nos controles** desligado, o host manda `remote` sem nada liberado, o player esconde os controles e todo pedido é recusado.
- **Versões futuras**: um tipo de mensagem desconhecido vira `UnknownControlMessage` e é ignorado, em vez de derrubar a conexão. Um tipo conhecido com um campo errado continua sendo erro.

## Placa de vídeo (1.2.0)

- As placas vêm do DXGI, cada adaptador lido à parte (um adaptador virtual que falha não esconde os outros), e da lista de dispositivos de vídeo do Windows (SetupAPI e cfgmgr32). Uma placa que o DXGI não mostra porque o Windows parou o driver (código 43), está sem driver (28), com o driver que não carregou (31 e 39), desativada (22) ou esperando reiniciar (14) aparece mesmo assim, com o motivo. Sem o driver do fabricante, o Windows usa o "Vídeo Básico da Microsoft" (o serviço `BasicDisplay`) e não sabe o modelo: a placa aparece como "Placa NVIDIA sem driver", por exemplo, com o motivo.
- A versão do driver vem do DXGI ou do registro da classe de vídeo; na NVIDIA ela é mostrada como no site ("31.0.15.5222" vira 552.22).
- A placa principal (`GpuInfo.Main`) é a de verdade com mais memória: as virtuais (Parsec, monitores virtuais, área de trabalho remota) e o vídeo básico ficam por último, e uma placa com problema continua sendo a principal (para o motivo aparecer). Uma NVIDIA ou AMD com problema que não informa a memória conta como uma dedicada de 4 GB, para não perder para a integrada.
- Só os encoders dos fabricantes presentes são testados (uma placa com problema também conta, porque o encoder dela pode funcionar mesmo assim). Enquanto cada um abre, o `FFmpegLog` guarda os erros e avisos do FFmpeg (no máximo 24 linhas, fora do caminho do vídeo), e o `GpuInfo.EncoderHint` transforma isso no motivo: driver da NVIDIA antigo para o NVENC (com a versão mínima), NVENC ocupado por outro app, driver que não carregou o NVENC, AMF ou Quick Sync.
- O cartão da Visão geral mostra a placa logo (sem esperar os encoders) e depois o encoder ou o motivo. O Diagnóstico lista cada placa com o driver, qual é a principal, o problema e a mensagem de cada encoder que não abriu.

## Desempenho da sessão (1.2.0)

Enquanto uma transmissão ou um player está no ar, o `SessionPerformance` pede ao Windows o timer de 1 ms (`timeBeginPeriod`), tira o processo do modo de eficiência do Windows 11 (EcoQoS, que com a janela minimizada ou na bandeja atrasava o ritmo de envio e ignorava o timer de 1 ms), sobe a prioridade do processo para acima do normal e põe o coletor de lixo no modo de baixa latência. Tudo volta ao normal quando a última sessão acaba.

## Volume de quem transmite (1.3.0)

Em muitos PCs o Windows aplica o volume geral antes de o ScreenFlow capturar o som (no loopback por app, quase sempre): baixar o volume para ouvir mais baixo deixava a transmissão baixa para todo mundo. O `VolumeCompensation` (no Core, com testes) multiplica o som capturado pelo inverso do volume do aparelho (lido e acompanhado pelo `AudioEndpointVolume` do WASAPI), até +60 dB, com um limitador para os picos. Mudo vira volume zero para a correção, e o som que sobra é o que o Windows ainda deixa passar.

Nem todo PC baixa o som antes da captura (placas com volume no hardware, fones Bluetooth com volume próprio). Um som que baixou com o volume nunca passa do teto que o volume deixa; se o som capturado passa desse teto por uns 100 ms seguidos, depois de 1 s sem mudar o volume, a correção desliga sozinha para aquele dispositivo. A opção fica em Configurações › Transmissão e vale na hora, com a transmissão no ar.

## Controles de mídia do Windows no player (1.3.0)

O `SystemMediaSession` liga os controles de mídia da janela do player (`SystemMediaTransportControls`, pelo `ISystemMediaTransportControlsInterop` com o HWND): o ScreenFlow aparece no painel do volume, na tela de bloqueio e para os apps que mostram o que está tocando, e responde às teclas de mídia. Na festa de música mostra a música que toca no PC de quem transmite (título, artista, capa e tempo); numa transmissão de tela, o nome de quem transmite. Tocar, pausar e pular viram os mesmos pedidos `mediacmd` dos botões do player, então só funcionam quando quem transmite deixa **Quem assiste pode mexer nos controles**; sem isso, a tecla de pausa tira e volta o som do player. A capa vai como um fluxo em memória e só é trocada quando muda.

## Canais da sala (1.3.0)

A sala virou um servidor no estilo do Discord, sem servidor:

- **Canais padrão** em todo mundo: texto #geral, #música e #prints-e-clipes; voz Geral, Jogando e Música. Cada PC pode criar até 6 canais (nomes de até 24 caracteres), que vão na presença num campo novo e aparecem para todo mundo enquanto quem criou está na sala. Um canal de texto com conversa continua na lista; um de voz, enquanto tem alguém nele. O `RoomChannels` (no Core, com testes) limpa os nomes, compara sem acento e sem diferença de maiúsculas e junta as listas de todo mundo (no máximo 40 de cada tipo).
- **Compatibilidade**: o #geral e a voz Geral são os de antes. Uma mensagem em outro canal leva o nome do canal num campo novo e só vai para quem anunciou que entende canais; a 1.2 e as mais antigas continuam vendo só o #geral. Estar na voz Geral liga a mesma marca de antes (`InVoice`), então a 1.2 ouve e é ouvida normalmente lá; num canal criado, a marca é outra (`InVoiceChannel`) e a 1.2 não vê a pessoa como na voz.
- **Voz por canal**: cada quadro de voz só vai para quem está no mesmo canal, e quem recebe ignora quadros de quem está em outro canal. Trocar de canal não fecha o microfone nem o motor de voz: tira as pessoas do canal antigo da mistura e anuncia o novo canal na hora.
- **Volume por pessoa**: o motor de voz aplica um ganho por pessoa (0 a 2, com limitador) antes da mistura. Os volumes ficam nas configurações (`PeerVolumes`, pelo id da pessoa) e valem nas próximas sessões.
- **Não lidas por canal**: cada canal de texto guarda as próprias 300 mensagens e as não lidas. O último canal de texto aberto e o último canal de voz ficam salvos.
- **1.4.1**: só o #geral e a voz Geral vêm prontos (os outros padrão saíram), e cada um cria os seus, até 12 por PC. No servidor, os canais são dele: ficam guardados em `canais.json`, qualquer pessoa cria, renomeia e apaga (até 40), e um canal de texto renomeado leva a conversa (o servidor lembra os nomes antigos em `canais-renomeados.json`, para quem ainda manda no nome velho).

## Chat guardado (1.3.0)

Com **Guardar o chat no Google Drive** ligado, o `ChatArchive` (no Core, com testes) grava cada mensagem numa pasta `ScreenFlow Chat`: um arquivo de texto por canal e por dia (`<canal>/<aaaa-mm-dd>.txt`, fácil de ler no celular pelo app do Drive), as imagens em `imagens/<id>.jpg` e um histórico em `historico/<aaaa-mm>.jsonl` para o app ler de volta. Tudo é gravado numa thread só, fora da interface, com uma fila; uma falha (o Drive fechou, a pasta sumiu) avisa uma vez e tenta de novo nas próximas mensagens. Ao abrir, as mensagens dos últimos dois meses voltam (no máximo 300 por canal), e uma imagem guardada volta da pasta sem precisar da rede, com o hash conferido.

A pasta do Google Drive para computador é achada sem login nem API: a unidade com o nome "Google Drive" (G:, no modo de streaming) e, dentro dela, "Meu Drive" ou "My Drive"; ou, no modo espelhado, a pasta dentro do usuário. Sem o Drive, dá para escolher qualquer pasta (uma pasta de outro serviço de nuvem também funciona).

## Sala da rede (UDP 47802)

Todo mundo com o ScreenFlow 1.1 aberto na mesma rede do Radmin se vê, conversa no chat e pode entrar na voz (na 1.3.0, em canais: veja **Canais da sala** acima). Não há servidor: tudo passa pela porta de descoberta, que o instalador já libera.

- **Pacotes** binários com cabeçalho de 20 bytes (`SR`, versão, tipo e o id de quem mandou) e no máximo 1400 bytes: presença, saída, chat, confirmação do chat, voz e pedido de histórico. Os anúncios em JSON das transmissões das versões 1.0.x chegam na mesma porta e alimentam a tela Assistir.
- **Presença** por broadcast nos adaptadores do Radmin a cada 2 s (e direto para quem já é conhecido ou foi adicionado pelo IP), com o nome, se está na voz, mudo, sem som e se está ao vivo (tela, som, câmera). Quem some por 7 s sai da lista.
- **Chat** direto para cada PC, com confirmação e até 6 tentativas. O histórico guarda as últimas 300 mensagens na memória (e, com o chat guardado ligado, também na pasta escolhida); quem chega pede o histórico aos outros.
- **Voz** direto para quem está na voz: Opus 32 kbps, 48 kHz mono, quadros de 20 ms, com portão de voz (só manda enquanto você fala) e cada quadro levando o anterior para cobrir uma perda isolada. Cada pessoa tem um buffer de jitter (de 40 a 240 ms) e todas são mixadas numa saída só. Sem som (ensurdecer) também desliga o microfone. **Ouvir meu microfone** (Configurações) toca o microfone no fone com um buffer curto, sem passar pela rede.
- **Perfil** (1.1.1): o nome vem de **Seu perfil** (no começo, o nome do PC). A foto vai na presença como uma referência (id e tamanho) num campo novo no fim do pacote, que as versões antigas ignoram; quem vê uma foto que ainda não tem baixa de quem anunciou.
- **Arquivos** (1.1.1): as fotos de perfil (JPEG 192×192, até 96 KB) e as imagens do chat (JPEG de até 1920 px, em torno de 600 KB, no máximo 2 MB) passam pela mesma porta. O id de um arquivo são os 16 primeiros bytes do SHA-256 do conteúdo. Quem quer pede (`BlobRequest`) tudo ou só as partes que faltam (até 600 por pedido); quem tem manda partes (`BlobChunk`) de 1200 bytes, em lotes, só para quem está na sala e no endereço de onde ela fala, com limite de pedidos por pessoa e de envios ao mesmo tempo (um pedido pequeno não vira uma enxurrada para outro endereço). O `RoomBlobDownloads` (no Core, com testes) pede de novo o que falta depois de 400 ms sem partes novas, com espera crescente; depois de 5 tentativas sem nada passa para a próxima pessoa que tem o arquivo (o autor da mensagem, quem repassou o histórico, os outros da sala) e desiste em 60 s. No fim, o hash precisa conferir. Os arquivos ficam em `%LOCALAPPDATA%\ScreenFlow\imagens` (`RoomBlobStore`: gravação atômica, conferência do hash ao ler, 24 MB na memória, limpeza do que não é usado há 30 dias ou passa de 300 MB, a sua foto fica sempre).
- **Imagens no chat**: a mensagem leva a imagem (id, tamanho, largura e altura) num campo novo; o texto vira a legenda. Sem legenda, o texto é "📷 Imagem (atualize o ScreenFlow para ver)", o que as versões 1.1.0 mostram. Quem manda abre o arquivo (qualquer formato que o Windows abre), vira conforme o EXIF, diminui e grava em JPEG (o que tira a localização e os outros dados da foto). Quem recebe só abre JPEG ou PNG, confere o tamanho antes (até 8192 de lado e 24 milhões de pixels) e abre já diminuído para mostrar.
- **Segurança**: os pacotes da sala **não** são criptografados nem autenticados pelo ScreenFlow. Eles contam com o túnel do Radmin VPN, e qualquer um na mesma rede do Radmin com o ScreenFlow aberto ouve a voz, lê o chat e vê as imagens. A transmissão de tela continua com ECDH + AES-GCM.

- **Tailscale sem servidor** (1.4.1): o Tailscale não repassa broadcast. A cada 30 s o app lê `tailscale status --json` e manda a presença direto para os PCs com Windows ligados na rede do Tailscale (no máximo 64); com a transmissão no Tailscale, o anúncio dela também vai direto para quem está na sala por lá.
- **Tamanho** (1.4.1): a sala guarda até 512 pessoas, o mesmo máximo do servidor. A voz, a presença e o chat usam a lista sem ordenar; só a tela ordena por nome.

## Servidor ScreenFlow (1.4.1)

O `ScreenFlowServer` (no Core) junta duas partes, nas portas TCP N e UDP N+1 (`StreamRelay`) e UDP N+2 (`RoomRelay`), com N = 47810. O guia de uso está em [SERVIDOR.md](SERVIDOR.md).

- **Quem transmite** (`HostSession.Server`): com **Transmitir também pelo servidor**, o host abre uma conexão a mais, só para o servidor. Manda `publish` (id da transmissão, nome, modo, chave pública ECDH), recebe o `challenge`, prova a senha do servidor como prova o PIN numa conexão direta, e recebe `published` e um `hello` do servidor. Daí em diante o servidor é, para o host, uma pessoa assistindo: recebe a mesma codificação, com um socket UDP próprio (o Windows escolhe a rede que chega no servidor). O servidor manda `audience` quando muda quem assiste por ele: quantas pessoas, os nomes, os decoders que todos têm e a menor tela e o menor FPS, e o host renegocia o codec e a qualidade com isso. Se a conexão cair, o host tenta de novo com espera crescente; senha errada e versão diferente param de tentar.
- **Quem assiste pelo servidor**: o viewer faz a conexão de sempre, com o id da transmissão no `hello`. Para ele, o servidor é o host: o handshake, as mensagens e os pacotes são os mesmos, com a senha do servidor no lugar do PIN. A aprovação de cada pessoa não vale pelo servidor.
- **Repasse da mídia**: o servidor não decodifica. Abre cada pacote com a chave de quem transmite, guarda o vídeo recente (`RelayTrackCache`, com a paridade do FEC) e cifra de novo para cada pessoa, com a chave dela. Um NACK de quem assiste é atendido pelo servidor na hora; só o que ele não tem vai para quem transmite. Um pacote repetido não é repassado duas vezes. Se quem transmite cair, quem assiste espera até 2 minutos pela volta.
- **Sala pelo servidor** (`NetworkRoom.Server` no app, `RoomRelay` no servidor): com um servidor configurado, a sala manda tudo para ele num envelope (`Relay`) com a lista de quem deve receber (até 32 ids por envelope; a voz de um canal cheio vai em vários envelopes). O servidor confere a senha (desafio e prova, como na transmissão), repassa e responde com a lista de quem está nele, os canais e as transmissões que estão nele, que aparecem na tela Assistir. Ele lê a presença e o chat que vão abertos (para a lista e para guardar o chat em `ScreenFlow Chat`, igual ao chat guardado do app); quem chega recebe as últimas 80 mensagens. O que vai lacrado na sala privada passa sem ser lido nem guardado.
- **Limites**: 16 transmissões, 64 pessoas assistindo cada uma e 128 pessoas na sala (até 64, 256 e 512). Senha errada tem limite por IP: 5 por minuto na transmissão (como o PIN) e 10 por minuto na sala, que também guarda pouco lugar para quem ainda não provou a senha (32 ao todo e 4 por IP), para ids inventados não tomarem o lugar de quem tem a senha. Na sala, a prova da senha vai até 3 vezes por desafio (o UDP pode perder uma) e de novo quando o servidor esquece o PC (depois de um tempo sem sinal ou de uma troca de endereço).
- **No app**: o `ServerService` resolve o endereço (IP ou nome do Tailscale, de novo a cada 20 s se não achar) e, em "Este PC é o servidor", roda o servidor dentro do app, com o chat e os canais em `%LOCALAPPDATA%\ScreenFlow\servidor`. A sala, a Transmissão e o Assistir usam o mesmo alvo.
- **Instalador e linha de comando**: `--modo-servidor`, `--entrar-servidor <endereço>`, `--instalar-tailscale` e `--instalar-radmin` (`StartupOptions`, no Core, com testes). O instalador grava o pedido em `%LOCALAPPDATA%\ScreenFlow\instalador.txt`, que o app lê uma vez ao abrir e apaga.

## Tailscale (1.4.1)

O `TailscaleCli` acha o `tailscale.exe`, lê o estado com `tailscale status --json` e liga com `tailscale up` (com `--unattended` no PC servidor). Quando falta entrar na conta, o próprio Tailscale imprime o link do login, e o app só abre no navegador um link do Tailscale (`TailscaleLogin`). O ScreenFlow nunca usa chave de autenticação. O `TailscaleInstaller` acha o MSI mais novo na página oficial de pacotes (`TailscaleDownload`, no Core, com testes: só HTTPS e só os endereços da Tailscale; se a página mudar, usa a última versão conhecida), baixa, confere o SHA-256 publicado ao lado e a assinatura Authenticode da Tailscale e roda o `msiexec` sem janelas, como administrador.

## Instalar o Radmin VPN (1.1.1)

Sem o Radmin VPN, a Visão geral e a Transmissão oferecem **Instalar o Radmin VPN**. O `RadminInstaller` lê a página oficial e pega o link do instalador mais novo (`RadminDownload`, no Core, com testes: só HTTPS, só os endereços da Famatech e só um arquivo `Radmin_VPN_x.y.z.exe`; se a página mudar, usa a última versão conhecida). Baixa com barra de progresso, confere a assinatura Authenticode com o `WinVerifyTrust` (arquivo íntegro, certificado confiável) e exige que quem assinou seja a Famatech; se não conferir, apaga o arquivo. Depois roda o instalador (Inno Setup) com `/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /SP-` como administrador (o Windows pede permissão), explica o código de saída e abre o Radmin VPN para a pessoa entrar numa rede. Com o Radmin já instalado e sem rede, o botão vira **Abrir o Radmin VPN** (o programa é achado pelo registro de desinstalação).

## Seguir a troca de quem transmite (1.5.0)

O `bye` ganhou `code`, `resumeSeconds` e `nextMode`. Com o botão **Trocar** (tela, câmera ou festa de música), o host manda o `bye` com o modo novo e 45 s de espera; ao encerrar, manda 180 s (o máximo aceito é 600). Quem assiste fica esperando e entra sozinho na transmissão nova, direto ou pelo servidor ScreenFlow, que também segura a transmissão esperando o host. Quem já assistia volta sem pedir aprovação de novo. Uma versão antiga lê só o `reason` e reconecta como numa queda.

## Várias transmissões em grade (1.5.0)

A tela Assistir guarda até 6 players abertos (`WatchPage.MaxGrid`), cada um com a sua `ViewerSession` (conexão, porta UDP local escolhida pelo Windows e decoder próprios). **Organizar em grade** divide a área útil do monitor (`ScreenArea`, sem a barra de tarefas) em células do mesmo tamanho: o `GridLayout` (no Core, com testes) escolhe o número de colunas que deixa cada célula maior para um vídeo 16:9 e centraliza a última linha incompleta. Só um player toca o som (o último ativado ou com o volume mexido); os outros ficam com o volume da sessão em zero, sem mudar o controle nem o volume guardado. A dica da bandeja e o cartão da transmissão na tela Assistir mostram quantas estão em grade.

## Tratamento da voz e mixer (1.5.0)

- **Quem fala** (`VoiceProcessing`, no Core, com testes): volume do microfone (−12 a +24 dB), ganho automático que só aprende nos trechos com fala (não sobe o ruído), compressor leve e limitador. **Quem ouve**: um nivelador por pessoa (até +12 dB para quem chega baixo ou numa versão antiga) e um limitador no fim do mix.
- **Buffer da voz**: o fim de uma frase não conta mais como buraco da rede (antes o atraso subia 10 ms por frase, até 240 ms), e o som entra e sai em rampa, sem estalos.
- **Mixer** (`AudioMixer`, `MixerPanel`): três barramentos independentes, `Voip`, `Streams` e `AppSounds`, cada um de 0 a 100% na curva do ouvido (`MixerCurve`), com mudo. Eles só se juntam na saída do Windows, então um nunca muda o outro, e o volume do Windows não é tocado. A voz da sala vai no `Voip`, o som das transmissões no `Streams` e os avisos, as mensagens de voz e as figurinhas no `AppSounds` (`AppSoundPlayer`). Vale na hora e fica guardado sozinho; todos os mixers abertos andam juntos.

## Servidores por rede do Radmin (1.5.0)

- **Chave** (`SpaceKeys`, no Core): PBKDF2-SHA256 (200 000 rodadas) do nome da rede do Radmin (sem espaços sobrando, sem invisíveis, em minúsculas) e da senha dela, ou a chave de um convite `SF2-…`. Quem está na mesma rede chega na mesma chave sem trocar nada; quem está em outra rede não abre nada, mesmo vendo os mesmos PCs pelo adaptador do Radmin.
- **Porta** (`RoomHub`): a UDP 47802 é dividida entre a sala da rede e os servidores. Cada pacote lacrado (AES-256-GCM, `RoomSeal`) vai só para o servidor cuja chave tem a mesma etiqueta; o resto (anúncios das transmissões, sala aberta e sala privada) vai para a sala da rede.
- **Canais** replicados entre os PCs (o último a mudar vale, com lápides para os apagados). Quem está no servidor conta aos outros quem mais está nele, só com endereços das redes deste PC.
- **App**: um `RoomServer` por servidor e o `RoomService` como coordenador (a voz fica em um servidor por vez). A lista fica em `servers.json` e o histórico de cada servidor em `servers/{id}.history`, cifrado (`EncryptedLog`, AES-256-GCM, com a chave protegida pelo DPAPI).

## Cargos, dono e transmissão só para membros (1.6.0)

- **Por que assinatura**: a chave de um servidor só prova que a pessoa está nele, não quem ela é. Por isso cada PC tem
  uma chave de assinatura P-256 própria (`SpaceSigner`, separada da chave das conversas privadas, guardada com o DPAPI em
  `SigningKey`). A chave pública vai na presença do servidor (campo 7) e é fixada na primeira vez (`SpaceMemberDirectory`).
- **Dono** (`SpaceCharter`): uma certidão assinada (id do dono, chave, data, época). Cada PC fixa a primeira que vê, ou a
  que o convite `SF3-…` indica (o convite leva o id do dono e o começo do hash da chave dele); outra certidão vira um aviso
  (`ConflictDetected`) e só passa a valer se a pessoa aceitar. Só o dono passa o servidor para outra pessoa (a nova
  certidão é assinada pelo dono anterior, em cadeia de até 8). Quem cria um servidor por convite vira o dono na hora; os
  servidores pela rede do Radmin e os da 1.5 começam sem dono, e quem criou reivindica em Cargos.
- **Registros** (`GovernanceEntry`, pacote `Governance` = 19, lacrado com a chave do servidor): cargo, cargos de uma
  pessoa, expulsão/banimento e perfil do servidor (nome, foto até 96 KB e cor), cada um assinado por quem fez. Vão a quem
  chega e de minuto em minuto, com limite de taxa por pessoa. `SpaceGovernance` calcula o mesmo resultado em todos os
  PCs, em qualquer ordem de chegada: primeiro o que o dono assinou, depois quem manda, do cargo mais alto para o mais
  baixo, cada um só podendo mexer no que está abaixo dele e só dando permissões que tem. Tirar o poder de alguém desfaz
  o que essa pessoa fez com ele; o registro anterior de outra pessoa sobre a mesma coisa volta a valer.
- **Permissões** (`SpacePermission`): assistir, transmitir, mandar mensagens, voz, apagar mensagens de outros, expulsar
  (até 24 h), banir, abrir e votar em enquete de expulsão, gerenciar canais, cargos e servidor, criar convites, pedir
  controle remoto, silenciar e administrador (tudo). O "@todos" vale para todo mundo; o dono pode tudo e ninguém age contra ele.
- **Expulsos e banidos**: cada PC deixa de ouvir a pessoa (presença, chat, voz e arquivos dela são ignorados) e tira ela
  da lista na hora. Limite honesto: num servidor pela rede do Radmin, quem foi banido ainda sabe a senha da rede e consegue
  ler o que passa; só trocar a senha da rede tira a chave dele.
- **Transmissão só para membros** (`StreamAccess`, "Quem pode assistir" na tela de Transmitir): sem anúncio aberto; só a
  presença cifrada do servidor diz que a pessoa está ao vivo (com todos os IPs). No handshake, um segredo derivado da chave
  do servidor e do id de quem transmite (HKDF) entra na prova junto com o PIN, e quem assiste assina a transcrição com a
  chave de assinatura dele; o host confere a assinatura e os cargos (`MemberGate`: expulso, banido ou sem "Assistir" é
  recusado). A cópia pelo servidor ScreenFlow fica desligada nesse modo, porque o servidor não conferiria quem é membro.
- **Conexão automática** (`ConnectionCandidates`): quem transmite atende também no Radmin e no Tailscale deste PC (e na
  rede local, quando a transmissão é só para membros) e anuncia todos os IPs (até 6). Quem assiste tenta primeiro o IP que
  funcionou da última vez e os da rede que também tem, um a cada 300 ms (ou na hora, se o anterior falhar), e fica com o
  primeiro que conectar.
- **App**: `RoomServer.Governance` (estado, `Can`, `CanActOn`, `Sanction`, `SaveRole`, `SetMemberRoles`, `SetProfile`,
  `ClaimOwnership`, `TransferOwnership`) e a janela `ServerRolesWindow` (menu do servidor › Cargos). Os registros ficam em
  `servers.json` (`Governance`, `Members`).

## Conversas privadas (1.5.0)

- **Identidade** (`DirectIdentity`): cada pessoa tem uma chave P-256, guardada com o DPAPI. A chave pública vai na presença e é fixada na primeira vez (TOFU). Uma chave diferente depois disso bloqueia a conversa até a pessoa aceitar, e o código de segurança (20 números, SHA-256 das duas chaves públicas) permite conferir com a outra pessoa.
- **Mensagens** (`DirectChat`, pacotes `Direct`/`DirectAck`): AES-GCM com a chave do par (ECDH + HKDF), confirmação de entrega assinada, fila com novas tentativas e sem duplicar. Imagens, arquivos, mensagens de voz e figurinhas vão lacrados com uma chave própria (`DirectCrypto.SealBlob`), que só viaja dentro da mensagem cifrada.
- **Neste PC** (`DirectStore`): histórico e lista de conversas cifrados.

## Arquivos do chat (TCP 47803, 1.5.0)

- O arquivo fica no PC de quem mandou (`FileShares`, até 2000, por 30 dias) e vem direto de lá por TCP (`FileTransferServer`, `FileDownload`, protocolo `SFF1`). A mensagem leva o nome, o tamanho, o SHA-256, a prévia e a chave; pelo servidor ScreenFlow, os endereços de quem mandou vêm só da mensagem.
- **Cifra**: sessão por HKDF a partir da chave da mensagem, prova HMAC de que quem pede tem a chave, blocos de 256 KB em AES-GCM.
- **Download**: em `{destino}.sfpart`, com o estado cifrado em `arquivos/baixando` (continua depois de fechar o app), até 3 ao mesmo tempo, SHA-256 conferido no fim (se não bater, o pedaço é apagado) e `Zone.Identifier` com `ZoneId=3`. Nomes limpos por `FileNames` (sem caminho, sem nomes reservados do Windows, sem extensão escondida). Programas e scripts nunca abrem pelo app.
- Limites: até 10 arquivos por vez e 4 GB cada. Vídeos tocam na `ChatVideoWindow` (MediaElement, codecs do Windows, fora do mixer).

## Mensagens de voz (1.5.0)

Opus 24 kbps mono, quadros de 20 ms, até 5 minutos (cerca de 190 KB por minuto), no contêiner `SFV1` (`VoiceNote`). A gravação usa o mesmo tratamento do microfone da voz. Vai como arquivo da sala (até 2 MB, conferido por SHA-256) no campo 3 dos extras do chat (`ChatVoice`); no privado, lacrada com a chave dentro da mensagem. Toca pelo `AppSoundPlayer` no barramento **Sons do aplicativo**, com velocidade 1,5× e 2× sem mudar o tom (`TimeStretcher`). Versões antigas veem um aviso para atualizar.

## Figurinhas (1.5.0)

- **Arquivo** `SFS1` (`Sticker`): até 512 px de lado, 300 quadros, 20 s de animação e 30 s de som Opus; quadros PNG, JPEG ou JPEG com transparência em PNG cinza, cada um trocando só o retângulo que muda. Tudo é conferido antes de abrir (o tamanho que o PNG e o JPEG dizem ter também), e o arquivo cabe como anexo da sala, mesmo cifrado no privado.
- **Chat**: campo 4 dos extras (`ChatSticker`); no privado, o arquivo vai cifrado e a chave dentro da mensagem. Versões antigas veem o nome da figurinha com um aviso.
- **Biblioteca** (`StickerLibrary`, pasta `figurinhas`): até 100 pacotes de 120 figurinhas, favoritas, recentes e busca sem acento; pacotes `.sfpack` para exportar e importar, conferidos antes de entrar.
- **Criador** (`StickerEditorWindow`): abre imagem (WIC), GIF, WebP (pelo FFmpeg, também animado) e vídeo (Media Foundation); recorte, tamanho (512, 384 ou 256), tirar fundo de cor lisa, trecho, quadros por segundo, repetições e som com atraso. A figurinha é montada de novo fora da thread da interface a cada mudança, nos limites das Configurações (tamanho, duração e som).

## Senhas guardadas (1.5.0)

Senhas, PIN e convites das configurações são gravados com o DPAPI da conta do Windows (`SecretProtection`, `WindowsSecretProtector`). As configurações antigas são convertidas uma vez, na primeira abertura.

## Canal de controle (TCP 47801)

Mensagens JSON com 4 bytes de tamanho.

1. Viewer → `hello` (versão do protocolo, decoders, limites de tela, porta UDP, chave pública ECDH)
2. Host → `challenge` (chave pública, nonce, se pede PIN)
3. Viewer → `auth` (HMAC derivado do segredo ECDH + PIN)
4. Host → `pending` (se aprovação manual) → `welcome` (salt, porta de mídia, perfil) ou `rejected`
5. Depois: `ping`/`pong` (relógio e RTT), `stats` (perda, RTT, banda, FPS decodificado, latência), `nack`, `keyframe`, `config`, `bwtest`/`bwresult`, `bye`; e, entre os que anunciam `remote-control`, `remote`, `media`, `apps`, `setquality`, `mediacmd` e `setapps`.

## Qualidade adaptativa e vários viewers

- O codec é o melhor comum a todos os viewers (AV1 > HEVC > H.264).
- O host usa a **pior** amostra entre os viewers: perda > 2% ou RTT 40 ms acima da base reduz bitrate (até 50% do perfil), depois FPS, depois resolução. Cinco segundos estáveis sobem um degrau.
- O bitrate por viewer nunca passa de 80% do upload medido dividido pelo número de viewers.
- O NVENC muda bitrate sem reiniciar; outras mudanças recriam o encoder com um keyframe.

## Firewall

(1.8.0) Uma regra de entrada por porta, só para o `ScreenFlow.exe`: UDP 47800, TCP 47801, UDP 47802 e TCP 47803; as do
servidor dentro do app (TCP 47810, UDP 47811 e UDP 47812) só no PC que hospeda o servidor. A regra geral "ScreenFlow
(aplicativo)", que liberava qualquer porta para o exe, saiu e é apagada na instalação, na atualização e quando o app recria as
regras. Detalhes e tabela em [SEGURANCA.md](./SEGURANCA.md) e [REDE.md](./REDE.md). O programa do servidor no Windows precisa
de uma regra própria, e no Linux o `install-server.sh` libera as portas no `ufw` ou no `firewalld`.

## Bandeja e encerramento

- Fechar a janela no X (com **Configurações › Geral › Fechar (X) leva o ScreenFlow para a bandeja**, ligado por padrão) só esconde a janela. Desde a 1.5.0, minimizar deixa o app na barra de tarefas, como qualquer programa: a transmissão, a voz e o chat continuam. Quando a transmissão acaba ou o player fecha, a janela volta sozinha (dá para desligar nas Configurações). A dica do ícone mostra se está ao vivo e o que está indo (tela, som, câmera), quantas pessoas assistem e a voz; o menu do botão direito tem abrir, transmitir ou encerrar, os controles da voz, o chat e **Sair do ScreenFlow**.
- Só uma cópia do app roda por vez (mutex `Local\ScreenFlow.Instancia`). Abrir de novo mostra a janela que já estava aberta.
- **Sair do ScreenFlow** (ou fechar com a bandeja desligada, ou o Windows desligando) encerra a sessão (manda `bye`, para áudio, pipeline, sockets, libera encoder/decoder/texturas/device D3D11), sai da sala da rede e só então fecha.

## Mapa dos fluxos de dados (1.8.0)

Cada etapa com o arquivo onde ela está (caminhos a partir de `src/`). É um mapa para achar o código; os detalhes de cada
parte estão nas seções acima e nos docs citados.

### Vídeo: do host ao viewer

| Etapa | Onde |
|---|---|
| Captura (monitor, janela, câmera) | `ScreenFlow.Infrastructure/Capture/WgcCapture.cs`, `DxgiDuplicationCapture.cs` (reserva), `CameraCapture.cs`; contrato em `ICaptureSource.cs`; recuperação de origem perdida em `ScreenFlow.Core/Media/CaptureRecovery.cs` |
| GPU: corte, máscaras, escala e BGRA→NV12 | `Capture/GpuDevice.cs`, `GpuColorConverter.cs`, `CaptureCrop.cs`; o laço é `HostSession.PipelineLoop` (`Session/HostSession.cs`) |
| Encoder (NVENC/AMF/QSV/software) | `ScreenFlow.Infrastructure/Media/VideoEncoder.cs` |
| Pacotes e FEC | `Packetizer.Split` e `Packetizer.WithFec` em `ScreenFlow.Core/Protocol/MediaPacket.cs`; guardados para NACK em `RetransmitCache.cs` |
| Ritmo de envio (pacer) | `Pacer` em `Session/HostSession.Pacing.cs` (`SendFrame` entrega os pacotes de cada viewer); orçamento de retransmissão em `Core/Protocol/RetransmitBudget.cs` |
| Cifra e envio UDP | `Core/Protocol/MediaSender.cs` (AES-GCM por viewer, `PacketCipher` em `Core/Security/SessionCrypto.cs`) para o socket de mídia (UDP 47800, dual-mode IPv6 pelo `Core/Protocol/MediaEndpoints.cs`) |
| Recepção, decifra e remontagem | `ViewerSession.ReceiveLoop` (`Session/ViewerSession.cs`) → `Core/Protocol/FrameReassembler.cs` (FEC, NACK, limites, ressincronização por salto de FrameId) |
| Decoder | `ViewerSession.DecodeLoop` → `Media/VideoDecoder.cs` (D3D11VA) |
| Render | `ScreenFlow.Infrastructure/Rendering/D3D11VideoPresenter.cs` (swapchain na GPU); reserva por CPU via `FrameReady` |

Controle de qualidade: o viewer manda `stats` (perda, RTT, jitter) pelo canal TCP; o host junta as amostras em
`Core/Media/LinkAggregator.cs` e decide em `Core/Media/AdaptiveBitrateController.cs`. A sonda do viewer (pacote `Probe`) sai
logo depois do `Welcome` (`ViewerSession.TimerLoopAsync`) e abre o caminho no firewall/NAT para a mídia do host
([SEGURANCA.md](SEGURANCA.md), [REDE.md](REDE.md)).

### Áudio da transmissão

Captura WASAPI/loopback por processo (`Media/AudioPipeline.cs`: `SystemAudioCapture`, com `ProcessLoopbackCapture.cs` e
`AppAudioMixer.cs`) → `OpusFramer`/`OpusEncoder` (mesmo arquivo) → o mesmo caminho de pacotes (`MediaPacketType.Audio` e
`AudioPair`, sem FEC de vídeo) → `ViewerSession` → `AudioPlayer` e `JitterBuffer` (`AudioPipeline.cs`) → `WasapiOut`. Quedas de
captura ou saída são reabertas com espera crescente (`Media/AudioRetry.cs`, `Core/Media/RetryBackoff.cs`).

### Sala UDP 47802: presença, chat, voz e mensagens privadas

`Room/NetworkRoom.cs` abre o socket IPv4 da sala e despacha por tipo de pacote (`Core/Room/RoomProtocol.cs`, `RoomFields.cs`):

- **Presença e descoberta**: `Network/DiscoveryService.cs` e a presença em `NetworkRoom`/`Core/Presence`.
- **Chat e arquivos pequenos**: `NetworkRoom`, `NetworkRoom.ChatControl.cs`, `Core/Room/RoomState.cs`, `RoomBlobs.cs`; a interface em
  `App/Services/RoomServer.cs`. Servidores e salas privadas: `NetworkRoom.Space.cs`, `PrivateRoom.cs`, `RoomSpaces.cs`.
- **Voz**: microfone → `Room/VoiceEngine.cs` (portão, ganho, Opus) → `NetworkRoom.SendVoice` → pacote `Voice` → um buffer de
  jitter por pessoa → mixagem e saída.
- **Mensagens privadas**: `NetworkRoom.Direct.cs` e `Core/Room/DirectChat.cs` (ECDH por par, AES-GCM, fila de reenvio) com o
  armazenamento cifrado em `DirectStore.cs`.
- **Servidores por rede e servidor embutido**: o mesmo protocolo passa por `Core/Server/RoomRelay.cs` (UDP 47812) e
  `StreamRelay.cs` (TCP 47810, mídia UDP 47811), ligados por `Core/Server/ScreenFlowServer.cs` e `App/Services/ServerService.cs`.
- Arquivos grandes: TCP 47803 (`Core/Room/RoomFiles.cs`, `App/Services/FileService.cs`).

### Chamadas privadas

Botão na conversa (`App/Pages/ChatPage.Calls.cs`) → `App/Services/CallService.cs` → `Core/Room/CallController.cs` e
`CallStateMachine.cs`. Sinais cifrados por par (`CallSignal.cs`) viajam como mensagem privada efêmera
(`DirectCallSignaling.cs`, `DirectChat.SendCall`); o áudio vai pela voz da sala em um canal `call-xxxxxxxx`, cifrado pelo
segredo da chamada (`CallMedia.cs`). Janela em `App/Windows/CallWindow.cs` e `App/MainWindow.Calls.cs`. Texto completo em
[CHAMADAS.md](CHAMADAS.md).

### Notificações

Fontes (mensagens, amizade, transmissão, arquivos, atualização, chamada, controle remoto) → `App/Services/Notifications.cs` →
`Core/Notifications/NotificationCenter.cs` (dedupe, agrupamento, não lidas) com `NotificationPolicy` (`Core/Presence/PresenceRules.cs`) e `PopupLimiter` (`NotificationText.cs`) →
sininho e pop-ups; segundo plano em `App/Services/NativeToast.cs` (toast) ou na bandeja; persistência cifrada em
`NotificationStore.cs`. O clique chama `MainWindow.OpenNotice`; pedidos críticos vêm de `App/MainWindow.CriticalNotices.cs` e
`MainWindow.Calls.cs`. Texto completo em [NOTIFICACOES.md](NOTIFICACOES.md).

### Controle remoto

Viewer: `App/Services/RemoteInputCapture.cs` captura mouse, teclado e controle → `Core/Control/InputSealer.cs` (AES-GCM, só
viewer→host, com sequência) → canal TCP 47801. Host: `HostSession` abre → `App/Services/RemoteControlService.cs` →
`Core/Control/RemoteControlRequests.cs` (pedidos), `RemoteControlHost.cs` e `RemoteInputGate.cs` (o que foi liberado, prazo,
pânico) → `Infrastructure/Control/InputInjector.cs` (`SendInput`) e o controle virtual (`VirtualGamepad.cs`, ViGEm). Pedidos chegam à central de
notificações. Regras em [CONTROLE-REMOTO.md](CONTROLE-REMOTO.md).

## Rede privada P2P (em desenvolvimento)

O túnel `SF-NET-v1` (`Core/PrivateNetwork`) ganhou um caminho P2P em `Core/PrivateNetwork/Ice`: `IceTransport` (um socket UDP para
túnel, STUN, checagens e TURN), `IceCandidate` (coleta), `IceAgent` (checagens, nomeação com histerese, consentimento),
`TurnAllocation`, `IceSignal` (sinais assinados) e `P2P` (amarra tudo ao rendezvous). O convidado tenta os endereços do convite e
o P2P na mesma rodada; o túnel só aceita um caminho depois do handshake autenticado. Mapeamento de porta por PCP/NAT-PMP
(`NatPmp.cs`) e UPnP. Detalhes, estados da tela, testes e limites em [REDE-PRIVADA.md](REDE-PRIVADA.md).
