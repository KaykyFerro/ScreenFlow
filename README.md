
<div align="center">
  <img src="./.github/assets/screenflow-banner.svg" alt="ScreenFlow — compartilhamento remoto de tela, áudio, chat e voz" width="100%" />

  <p><strong>Compartilhamento remoto de tela, câmera e áudio. Sala com chat e voz. Seu próprio servidor quando precisar.</strong></p>

  <p>
    <a href="https://github.com/KaykyFerro/ScreenFlow/releases/latest"><img src="https://img.shields.io/github/v/release/KaykyFerro/ScreenFlow?style=for-the-badge&logo=github&color=16a6a0" alt="Última versão" /></a>
    <a href="https://github.com/KaykyFerro/ScreenFlow/actions/workflows/windows-build.yml"><img src="https://img.shields.io/github/actions/workflow/status/KaykyFerro/ScreenFlow/windows-build.yml?branch=main&style=for-the-badge&label=Windows%20CI" alt="Windows CI" /></a>
    <a href="https://github.com/KaykyFerro/ScreenFlow/actions/workflows/server-build.yml"><img src="https://img.shields.io/github/actions/workflow/status/KaykyFerro/ScreenFlow/server-build.yml?branch=main&style=for-the-badge&label=Server%20CI" alt="Server CI" /></a>
    <img src="https://img.shields.io/badge/.NET-10.0-512BD4?style=for-the-badge&logo=dotnet&logoColor=white" alt=".NET 10" />
    <img src="https://img.shields.io/badge/Windows-10%20%2F%2011-0078D4?style=for-the-badge&logo=windows&logoColor=white" alt="Windows 10 e 11" />
    <img src="https://img.shields.io/badge/license-not%20declared-red?style=for-the-badge" alt="Licença do projeto não declarada" />
  </p>

  <p>
    <a href="https://github.com/KaykyFerro/ScreenFlow/releases/latest/download/ScreenFlow-Setup-win-x64.exe"><strong>⬇ Baixar para Windows</strong></a>
    &nbsp; · &nbsp;
    <a href="https://github.com/KaykyFerro/ScreenFlow/releases/latest">Todas as versões</a>
    &nbsp; · &nbsp;
    <a href="./docs/SERVIDOR.md">Servidor próprio</a>
  </p>
</div>

---

## O que é o ScreenFlow?

O **ScreenFlow** é um aplicativo desktop para Windows que transmite a tela, a câmera e o áudio do PC para outras pessoas pela rede. Ele funciona diretamente entre computadores usando **Radmin VPN**, **Tailscale** ou uma rede local confiável. Quando é melhor centralizar o tráfego, também pode usar um **servidor ScreenFlow próprio**, executado no Windows ou Linux.

Com GPU e rede compatíveis, a transmissão pode chegar a **4K (3840 × 2160) e 165 FPS**. O aplicativo também inclui uma sala de rede com chat, imagens, canais de voz e compartilhamento de áudio.

| Compartilhamento | Sala e comunicação | Infraestrutura |
|---|---|---|
| Tela, janela ou câmera | Chat com imagens, arquivos e figurinhas | Conexão direta ou via VPN |
| Áudio do PC ou de um app | Voz com canais e mensagens de voz | Servidor próprio opcional |
| Festa de música sem vídeo | Servidores por rede do Radmin | Windows e Linux no servidor |
| Controles de mídia e qualidade | Conversas privadas cifradas | Atualização com SHA-256 |
| Troca entre tela, câmera e festa ao vivo | Mixer com 3 volumes | Senhas guardadas com DPAPI |

## Recursos

### Transmissão em tempo real

- **Tela ou janela:** captura de monitor ou janela, com opções de resolução e FPS.
- **Câmera:** webcam ou placa de captura. A câmera só é ativada quando alguém entra.
- **Câmera junto com a tela:** a webcam aparece em uma janela sobre o vídeo principal.
- **Festa de música:** transmite somente o áudio do PC ou de um aplicativo, sem vídeo, com Opus estéreo de até 320 kbps.
- **Qualidade ajustável ao vivo:** resolução, FPS e bitrate podem ser alterados sem encerrar a transmissão. Também existe a opção de qualidade fixa.
- **Controles para quem assiste:** quando o host permite, o viewer pode trocar a qualidade, controlar a reprodução de mídia e pedir para excluir aplicativos do áudio transmitido.
- **Várias transmissões em grade:** assista até 6 transmissões ao mesmo tempo, lado a lado, com o som de uma por vez.
- **Trocar sem derrubar ninguém:** quem transmite troca entre tela, câmera e festa de música, e quem assiste segue sozinho para a transmissão nova, direto ou pelo servidor.
- **Vários viewers:** o host codifica o vídeo uma vez e envia uma cópia para cada pessoa. O aplicativo mede a rede e pode reduzir bitrate, FPS e resolução para se adaptar ao upload disponível.

### Sala de rede

- Canais de texto e voz, incluindo canais criados pelos participantes.
- **Servidores por rede do Radmin:** quem digita o nome e a senha da mesma rede do Radmin cai no mesmo servidor, com canais, voz e conversa próprios. Também dá para entrar por convite.
- **Conversas privadas** entre duas pessoas, cifradas com uma chave só das duas.
- Chat com imagens anexadas, coladas com Ctrl+V ou arrastadas para a conversa.
- **Arquivos** de até 4 GB, direto do PC de quem mandou, com pausar, continuar e conferência por SHA-256.
- **Mensagens de voz** gravadas no chat, com player em 1×, 1,5× e 2×.
- **Figurinhas** paradas, animadas e com som, com criador, favoritas e pacotes para exportar e importar.
- Perfis com nome e foto.
- Volume individual de cada participante, de 0% a 200%, e opção de silenciar somente para você.
- Voz com ganho automático, compressor e limitador, e um **mixer** com volumes separados para a voz, as transmissões e os sons do app, sem mexer no volume do Windows.
- Histórico de conversas em arquivos locais, inclusive em uma pasta sincronizada pelo Google Drive para computador.

### Servidor ScreenFlow

O servidor é opcional. Quando usado, o host envia **uma única transmissão** ao servidor; ele distribui o fluxo aos viewers. A sala, o chat, a voz e os canais também podem passar por ele.

O servidor pode rodar como parte do aplicativo Windows ou como programa independente em:

- Windows x64
- Linux x64
- Linux ARM64

O guia de instalação, portas, firewall, senhas e configuração do Tailscale/Radmin está em **[docs/SERVIDOR.md](./docs/SERVIDOR.md)**.

## Como funciona

O ScreenFlow pode operar em conexão direta ou com um servidor intermediário:

```mermaid
flowchart LR
    A["PC que transmite<br/>ScreenFlow Windows"] -->|"UDP / mídia"| B{"Rota"}
    B -->|"Direto pela VPN ou LAN"| C["PCs que assistem"]
    B -->|"Uma cópia"| D["Servidor ScreenFlow"]
    D -->|"Distribuição"| C
    A <-->|"TCP / controle"| C
    A <-->|"Sala, chat e voz"| C
    D <-->|"Sala, chat e voz"| C
```

Na rota direta, os computadores precisam estar na mesma rede lógica. Com o servidor, os participantes se conectam ao endereço e à senha configurados nele.

## Downloads

<sub>Versão estável atual: **v1.5.1**. Os links abaixo usam a release mais recente do GitHub.</sub>

| Pacote | Plataforma | Download |
|---|---|---|
| Aplicativo + instalador | Windows x64 | [ScreenFlow-Setup-win-x64.exe](https://github.com/KaykyFerro/ScreenFlow/releases/latest/download/ScreenFlow-Setup-win-x64.exe) |
| Servidor independente | Windows x64 | [ScreenFlow-Servidor-win-x64.zip](https://github.com/KaykyFerro/ScreenFlow/releases/latest/download/ScreenFlow-Servidor-win-x64.zip) |
| Servidor independente | Linux x64 | [ScreenFlow-Servidor-linux-x64.tar.gz](https://github.com/KaykyFerro/ScreenFlow/releases/latest/download/ScreenFlow-Servidor-linux-x64.tar.gz) |
| Servidor independente | Linux ARM64 | [ScreenFlow-Servidor-linux-arm64.tar.gz](https://github.com/KaykyFerro/ScreenFlow/releases/latest/download/ScreenFlow-Servidor-linux-arm64.tar.gz) |

Cada pacote possui um arquivo **.sha256** na mesma release. Confira o hash antes de instalar ou executar um arquivo baixado.

**Windows PowerShell**
    
    Get-FileHash .\ScreenFlow-Setup-win-x64.exe -Algorithm SHA256

**Linux**

    sha256sum ScreenFlow-Servidor-linux-x64.tar.gz

Compare o resultado com o conteúdo do arquivo .sha256 correspondente.

## Instalação e primeiro uso

### 1. Conectar os computadores

Instale o [Radmin VPN](https://www.radmin-vpn.com/) ou o [Tailscale](https://tailscale.com/) nos computadores e coloque todos na mesma rede. O ScreenFlow também funciona em uma LAN confiável, desde que as portas necessárias estejam acessíveis.

### 2. Instalar o ScreenFlow

Baixe e execute o instalador:

**[Baixar ScreenFlow para Windows x64](https://github.com/KaykyFerro/ScreenFlow/releases/latest/download/ScreenFlow-Setup-win-x64.exe)**

O instalador configura as regras padrão do Firewall do Windows e pode auxiliar na instalação do Radmin VPN ou do Tailscale. O Windows solicitará a autorização necessária para as alterações de rede.

### 3. Transmitir

1. Abra **Visão geral** ou **Transmissão**.
2. Escolha **Tela**, **Câmera** ou **Festa de música**.
3. Ajuste a qualidade e clique em **Iniciar transmissão**.
4. Envie seu IP do Radmin (26.x), do Tailscale (100.x) ou o endereço acessível na LAN para quem vai assistir.

### 4. Assistir

1. Abra **Assistir**.
2. Selecione uma transmissão encontrada na rede ou informe o IP do host.
3. Digite o PIN caso o host tenha ativado essa proteção.
4. Use os controles do player para tela cheia, volume local, estatísticas e, quando permitido pelo host, controles remotos de mídia e qualidade.

## Requisitos

### Aplicativo desktop

| Item | Requisito |
|---|---|
| Sistema operacional | Windows 10 versão 2004 (build 19041) ou posterior, ou Windows 11 |
| Arquitetura | x64 |
| Captura e vídeo | GPU com encoder/decoder por hardware recomendado |
| Codecs de vídeo | AV1, HEVC ou H.264, conforme o hardware |
| Rede | Radmin VPN, Tailscale ou LAN com conectividade entre os PCs |

O ScreenFlow detecta NVENC (NVIDIA), AMF (AMD) e Intel Quick Sync. A ordem de preferência é AV1 → HEVC → H.264. Quando não há encoder por hardware disponível, existe fallback por software, mas **4K a 165 FPS não é uma meta realista nesse cenário**.

### Servidor independente

O servidor .NET 10 é publicado como executável autocontido para Windows x64 e Linux x64/ARM64. Não é necessário instalar o SDK .NET no computador que apenas executa os pacotes publicados.

### Largura de banda estimada

Os valores abaixo são referências de transmissão por viewer, não garantias. O resultado depende do conteúdo, codec, GPU e qualidade real da conexão.

| Qualidade | Upload aproximado por viewer | 10 viewers |
|---|---:|---:|
| 1080p · 60 FPS | 15–20 Mbps | 150–200 Mbps |
| 1440p · 144 FPS | ~50 Mbps | ~500 Mbps |
| 4K · 60 FPS | 45–50 Mbps | 450–500 Mbps |
| 4K · 165 FPS | ~120 Mbps | ~1,2 Gbps |

O aplicativo reserva uma parte do upload medido e ajusta bitrate, FPS e resolução quando a rede fica limitada. O limite padrão de viewers pode ser alterado nas configurações.

## Portas de rede

| Porta | Protocolo | Finalidade |
|---:|---|---|
| 47800 | UDP | Vídeo, áudio, FEC e teste de banda |
| 47801 | TCP | Handshake, controle, NACK e estatísticas |
| 47802 | UDP | Descoberta, presença, chat e voz da sala e dos servidores por rede |
| 47803 | TCP | Arquivos do chat, direto entre os PCs (desde a 1.5.0) |
| 47810 | TCP | Controle do servidor ScreenFlow |
| 47811 | UDP | Mídia encaminhada pelo servidor |
| 47812 | UDP | Sala, presença, chat, voz e canais no servidor |

As portas padrão são configuradas pelo instalador. Caso sejam alteradas, os dois lados da conexão precisam usar os mesmos valores. Para instalação de servidor, consulte o [guia de rede](./docs/SERVIDOR.md).

## Segurança e privacidade

- Cada conexão de mídia usa troca de chaves **ECDH P-256** e criptografia **AES-GCM** dos pacotes.
- O PIN é opcional. A prova do PIN deriva do segredo da conexão; o aplicativo também limita tentativas incorretas por endereço IP.
- O host pode exigir aprovação individual antes de permitir que alguém assista.
- Nos **servidores por rede**, tudo vai lacrado com AES-256-GCM, com a chave que sai do nome e da senha da rede do Radmin (ou do convite). Quem sabe esse nome e essa senha consegue entrar, então trate-os como a senha do servidor.
- As **conversas privadas** usam uma chave só das duas pessoas (ECDH P-256 e AES-GCM). A chave pública de cada pessoa é fixada na primeira conversa; se mudar, a conversa fica bloqueada até você aceitar, e um código de segurança permite conferir com a outra pessoa.
- Os **arquivos do chat** vão cifrados, direto de PC para PC. O arquivo recebido é conferido por SHA-256, ganha a marca de "veio da internet" e nunca abre sozinho.
- A voz e o chat da **sala da rede** (fora da sala privada e dos servidores por rede) **não são criptografados pelo próprio ScreenFlow**. Em redes Radmin VPN ou Tailscale, eles contam com a proteção do túnel. Em uma LAN comum, use somente uma rede confiável.
- Senhas, PIN e convites ficam cifrados nas configurações com a proteção da conta do Windows (DPAPI). O histórico dos servidores e das conversas privadas fica cifrado neste PC.
- O chat guardado em pasta (Google Drive ou outra) fica em texto simples. Escolha um local adequado para as conversas e imagens.
- O servidor independente processa a mídia que encaminha e deve ser tratado como infraestrutura confiável.
- Downloads de atualizações do aplicativo são realizados por HTTPS a partir do GitHub e verificados por SHA-256 antes da instalação.

Leia a documentação de [arquitetura](./docs/ARCHITECTURE.md) e do [servidor](./docs/SERVIDOR.md) antes de expor serviços em uma rede.

## Arquitetura e tecnologias

| Camada | Tecnologia | Responsabilidade |
|---|---|---|
| Aplicativo desktop | C# · .NET 10 · WPF | Interface Windows e ciclo de vida do app |
| Núcleo | C# · .NET 10 | Protocolo, configurações, modelos e regras |
| Captura de tela | Windows.Graphics.Capture · DXGI | Captura de monitor e janela |
| GPU | Direct3D 11 · Vortice | Conversão, processamento e renderização |
| Vídeo | FFmpeg 7.1 · FFmpeg.AutoGen | Encode/decode e integração com hardware |
| Áudio | WASAPI · NAudio · Opus | Captura, mixagem e reprodução |
| Rede | UDP · TCP · AES-GCM | Transporte de mídia, controle e proteção |
| Servidor | .NET 10 | Relay de mídia e serviços de sala |
| Testes | xUnit · GitHub Actions | Testes automatizados e smoke tests |

### Estrutura do repositório

    ScreenFlow/
    ├── .github/
    │   ├── assets/                 Banner do README
    │   └── workflows/              CI, testes e release
    ├── deploy/linux/               Scripts de instalação do servidor Linux
    ├── docs/                       Arquitetura, servidor, desenvolvimento e suporte
    ├── installer/                  Script do instalador Inno Setup
    ├── scripts/                    Download das DLLs FFmpeg
    ├── src/
    │   ├── ScreenFlow.App/          Aplicativo desktop WPF
    │   ├── ScreenFlow.Core/         Núcleo e protocolo
    │   ├── ScreenFlow.Infrastructure/ Captura, GPU, mídia, rede e dispositivos
    │   └── ScreenFlow.Server/       Servidor independente
    ├── tests/
    │   └── ScreenFlow.Tests/        Testes automatizados
    ├── Directory.Build.props
    └── ScreenFlow.sln

## Desenvolvimento

### Pré-requisitos

- Windows 10/11 x64 para executar e compilar o aplicativo desktop.
- .NET 10 SDK.
- PowerShell para baixar as DLLs de FFmpeg.
- Git.

### Restaurar, testar e executar

Na raiz do repositório, em PowerShell:

    ./scripts/fetch-ffmpeg.ps1
    dotnet restore
    dotnet test ScreenFlow.sln
    dotnet run --project src/ScreenFlow.App

O script baixa a build compartilhada LGPL do FFmpeg 7.1 usada pelo pacote FFmpeg.AutoGen. Sem essas DLLs, o aplicativo pode abrir sem conseguir inicializar os encoders/decoders de mídia.

### Diagnóstico e autoteste

    ScreenFlow.exe --diagnostico
    ScreenFlow.exe --autoteste
    ScreenFlow.exe --capturas C:\ScreenFlow-Capturas

- **--diagnostico:** registra adaptadores, codecs, portas, firewall, câmeras e informações de rede.
- **--autoteste:** executa testes locais de mídia, sala, controles e servidor.
- **--capturas:** salva imagens das telas do aplicativo com dados de exemplo.

Consulte **[docs/DEVELOPMENT.md](./docs/DEVELOPMENT.md)** para o fluxo de compilação e release, **[docs/ARCHITECTURE.md](./docs/ARCHITECTURE.md)** para os detalhes internos e **[docs/TROUBLESHOOTING.md](./docs/TROUBLESHOOTING.md)** para resolver problemas.

## Integração contínua

Os workflows do GitHub Actions executam validações independentes:

| Workflow | O que verifica |
|---|---|
| Windows build and tests | Build do desktop, testes, diagnóstico, autoteste e capturas de telas |
| Server build and tests | Testes do núcleo/servidor, publicação Linux x64/ARM64 e smoke tests |
| Release | Build do instalador Windows, servidor Windows/Linux e geração dos arquivos SHA-256 |

Para publicar uma versão, crie uma tag no formato **vX.Y.Z** na branch principal. O workflow de release gera os pacotes e cria a release com os respectivos checksums.

## Documentação

- [Guia de uso e instalação](#instalação-e-primeiro-uso)
- [Arquitetura técnica](./docs/ARCHITECTURE.md)
- [Servidor ScreenFlow](./docs/SERVIDOR.md)
- [Desenvolvimento e compilação](./docs/DEVELOPMENT.md)
- [Decisões técnicas](./docs/TECHNICAL_DECISIONS.md)
- [Solução de problemas](./docs/TROUBLESHOOTING.md)
- [Notas da versão 1.5.1](./docs/NOTAS-1.5.1.md)
- [Notas da versão 1.5.0](./docs/NOTAS-1.5.0.md)

## Licença do projeto

<sub><strong>Licença do código principal: ainda não declarada.</strong></sub>

Este repositório não possui um arquivo LICENSE na raiz. Portanto, não presuma que o código do ScreenFlow está sob MIT, GPL ou outra licença de código aberto. A ausência de uma licença explícita não concede automaticamente permissão para redistribuir, modificar ou publicar versões derivadas do projeto. A licença do código principal precisa ser definida pelo mantenedor.

### Licenças de terceiros

| Componente | Uso no ScreenFlow | Licença / observação |
|---|---|---|
| FFmpeg 7.1 (build compartilhada BtbN) | Encode e decode de áudio/vídeo | LGPL; DLLs sem modificação. A publicação inclui ffmpeg/LICENSE.txt e ffmpeg/SOURCE.txt junto às bibliotecas |
| FFmpeg.AutoGen | Bindings .NET para FFmpeg | MIT |
| NAudio | APIs de áudio no Windows | MIT |
| Nefarius.ViGEm.Client | Controle de jogo virtual (controle remoto, 1.6.0) | MIT |
| Vortice.Direct3D11 / Vortice.DXGI | Integração Direct3D 11 e DXGI | MIT |
| Inter | Fonte incorporada à interface | SIL Open Font License 1.1; aviso distribuído em licenses/Inter-OFL.txt |

As licenças e avisos dos componentes de terceiros não substituem nem definem a licença do código original do ScreenFlow. Consulte também os arquivos de licença distribuídos junto ao aplicativo e os repositórios oficiais dos componentes.

## Créditos

Desenvolvido por **KaykyFerro**.

- Repositório: [github.com/KaykyFerro/ScreenFlow](https://github.com/KaykyFerro/ScreenFlow)
- Releases: [versões e downloads](https://github.com/KaykyFerro/ScreenFlow/releases)
- Problemas e sugestões: [GitHub Issues](https://github.com/KaykyFerro/ScreenFlow/issues)

<p align="center">
  <sub>ScreenFlow · sua tela, seu áudio, sua sala.</sub>
</p>
