
<div align="center">
  <img src="./.github/assets/screenflow-banner.svg" alt="ScreenFlow — compartilhamento remoto de tela, áudio, chat e voz" width="100%" />

  <p><strong>Compartilhamento remoto de tela, câmera e áudio. Sala com chat e voz. Conexão direta entre PCs por Radmin VPN ou Tailscale.</strong></p>

  <p>
    <a href="https://github.com/Morfy3D/ScreenFlow/releases/latest"><img src="https://img.shields.io/github/v/release/Morfy3D/ScreenFlow?style=for-the-badge&logo=github&color=16a6a0" alt="Última versão" /></a>
    <a href="https://github.com/Morfy3D/ScreenFlow/actions/workflows/windows-build.yml"><img src="https://img.shields.io/github/actions/workflow/status/Morfy3D/ScreenFlow/windows-build.yml?branch=main&style=for-the-badge&label=Windows%20CI" alt="Windows CI" /></a>
    <img src="https://img.shields.io/badge/.NET-10.0-512BD4?style=for-the-badge&logo=dotnet&logoColor=white" alt=".NET 10" />
    <img src="https://img.shields.io/badge/Windows-10%20%2F%2011-0078D4?style=for-the-badge&logo=windows&logoColor=white" alt="Windows 10 e 11" />
    <img src="https://img.shields.io/badge/license-not%20declared-red?style=for-the-badge" alt="Licença do projeto não declarada" />
  </p>

  <p>
    <a href="https://github.com/Morfy3D/ScreenFlow/releases/latest/download/ScreenFlow-Setup-win-x64.exe"><strong>⬇ Baixar para Windows</strong></a>
    &nbsp; · &nbsp;
    <a href="https://github.com/Morfy3D/ScreenFlow/releases/latest">Todas as versões</a>
  </p>
</div>

---

## O que é o ScreenFlow?

O **ScreenFlow** é um aplicativo desktop para Windows que transmite a tela, a câmera e o áudio do PC diretamente para outras pessoas pela rede. Nesta linha, o foco é a conexão entre computadores usando **Radmin VPN**, **Tailscale** ou uma rede local confiável. A distribuição do servidor independente para Windows/Linux foi pausada e está preservada separadamente.

Com GPU e rede compatíveis, a transmissão pode chegar a **4K (3840 × 2160) e 165 FPS**. O aplicativo também inclui uma sala de rede com chat, imagens, canais de voz e compartilhamento de áudio.

| Compartilhamento | Sala e comunicação | Infraestrutura |
|---|---|---|
| Tela, janela ou câmera | Chat com imagens, arquivos e figurinhas | Conexão direta ou via VPN |
| Áudio do PC ou de um app | Voz com canais e mensagens de voz | Radmin VPN / Tailscale |
| Festa de música sem vídeo | Servidores por rede do Radmin | Aplicativo desktop Windows x64 |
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
- **Trocar sem derrubar ninguém:** quem transmite troca entre tela, câmera e festa de música, e quem assiste segue sozinho para a transmissão nova, diretamente pela rede.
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

### Rede privada (ScreenFlow Network, experimental)

Uma rede virtual criada dentro do ScreenFlow, por link de convite (`screenflow://network/join/…`), como terceira opção ao lado do Radmin e do Tailscale. **Ainda não foi testada entre dois PCs de verdade**; o que existe, o que foi provado no CI do Windows e o que falta está em [docs/REDE-PRIVADA.md](./docs/REDE-PRIVADA.md).

- Túnel cifrado e autenticado dos dois lados (protocolo próprio, que ainda precisa de revisão criptográfica externa), só para o prefixo virtual: **não troca a rota padrão e não expõe a rede da sua casa**.
- Um serviço do Windows pequeno cria o adaptador virtual (Wintun); ativar pede a permissão do Windows uma vez e o desinstalador remove tudo.
- A tela mostra o **caminho real** (IPv6 direto, IPv4 direto ou desconectado) e um diagnóstico que diz, com grau de certeza, se há CGNAT, NAT duplo, IPv6 ou firewall no caminho. Quem está atrás de CGNAT ou de NAT simétrico **não conecta** nesta versão: não há furo de NAT (hole punching) nem relay.
- Tutorial ilustrado para abrir a porta no roteador, com um roteiro para o modem Claro Fibra + ZTE ZXHN F6600P (descrito pelo que se sabe do modelo, não conferido num aparelho real). O ScreenFlow nunca pede a senha do modem nem manda usar DMZ ou desligar o firewall.

## Como funciona

O modo recomendado é ponto a ponto: host e viewers precisam estar na mesma rede lógica do **Radmin VPN** ou do **Tailscale** (ou em uma LAN confiável). O vídeo e o áudio seguem diretamente do PC que transmite para cada PC que assiste.

```mermaid
flowchart LR
    A["PC que transmite<br/>ScreenFlow Windows"] -->|"UDP / mídia"| B["PCs que assistem"]
    A <-->|"TCP / controle"| B
    A <-->|"Sala, chat e voz pela VPN/LAN"| B
```

O ScreenFlow não exige um servidor externo para o uso ponto a ponto. O servidor independente para Windows/Linux está fora da linha ativa e não é produzido pelos workflows de build ou release.

## Novidades da 1.8.0 (em revisão)

<sub>Ainda não lançada: o que aparece aqui está no branch de revisão. Detalhes e a lista do que falta testar em PCs reais em [NOTAS-1.8.0](./docs/NOTAS-1.8.0.md).</sub>

- **Central de notificações:** o sininho guarda o histórico, agrupa, conta não lidas, leva ao destino ao clicar e usa a notificação nativa do Windows com a janela em segundo plano. Veja [NOTIFICACOES.md](./docs/NOTIFICACOES.md).
- **Chamadas privadas e salas privadas de voz** entre amigos, com o áudio cifrado. Funcionam só entre quem tem uma sala ou servidor em comum. Veja [CHAMADAS.md](./docs/CHAMADAS.md).
- **Segurança:** quem transmite agora prova quem é antes do PIN (`host-auth-v1`), limites antes da autenticação, uma regra de firewall por porta (sem a regra geral do aplicativo) e controle remoto aprovado um a um. Veja [SEGURANCA.md](./docs/SEGURANCA.md) e [CONTROLE-REMOTO.md](./docs/CONTROLE-REMOTO.md).
- **Mídia e rede:** bitrate adaptativo mais estável, orçamento de retransmissão por viewer, recuperação de captura e de áudio perdidos e mídia UDP em IPv6 dual-mode. Veja [REDE.md](./docs/REDE.md).
- **Atualizador** lendo as releases de `Morfy3D/ScreenFlow`.

## Downloads

<sub>Versão estável atual: **v1.7.8**. A 1.8.0 está em revisão e ainda não foi lançada. Os links abaixo usam a release mais recente do GitHub.</sub>

| Pacote | Plataforma | Download |
|---|---|---|
| Aplicativo + instalador | Windows x64 | [ScreenFlow-Setup-win-x64.exe](https://github.com/Morfy3D/ScreenFlow/releases/latest/download/ScreenFlow-Setup-win-x64.exe) |

O instalador possui um arquivo **.sha256** na mesma release. Confira o hash antes de instalar.

**Windows PowerShell**
    
    Get-FileHash .\ScreenFlow-Setup-win-x64.exe -Algorithm SHA256

Compare o resultado com o conteúdo de `ScreenFlow-Setup-win-x64.exe.sha256`.

## Instalação e primeiro uso

### 1. Conectar os computadores

Instale o [Radmin VPN](https://www.radmin-vpn.com/) ou o [Tailscale](https://tailscale.com/) nos computadores e coloque todos na mesma rede. O ScreenFlow também funciona em uma LAN confiável, desde que as portas necessárias estejam acessíveis.

### 2. Instalar o ScreenFlow

Baixe e execute o instalador:

**[Baixar ScreenFlow para Windows x64](https://github.com/Morfy3D/ScreenFlow/releases/latest/download/ScreenFlow-Setup-win-x64.exe)**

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

O servidor embutido usa 47810 (TCP), 47811 (UDP) e 47812 (UDP) só no PC que é o servidor. Cada regra do firewall libera uma porta e só para o `ScreenFlow.exe`; veja [SEGURANCA.md](./docs/SEGURANCA.md) e [REDE.md](./docs/REDE.md).

As portas do modo direto são configuradas pelo instalador. Caso sejam alteradas, os dois lados da conexão precisam usar os mesmos valores. Em Radmin VPN e Tailscale, os PCs precisam estar na mesma rede lógica.

## Segurança e privacidade

- Cada conexão de mídia usa troca de chaves **ECDH P-256** e criptografia **AES-GCM** dos pacotes.
- Desde a 1.8.0 (em revisão), quem transmite **assina o handshake** (`host-auth-v1`) e quem assiste confere antes de mandar o PIN, com confiança no primeiro uso (TOFU). O canal de controle TCP (chat, pedidos) ainda **não é cifrado**; veja [SEGURANCA.md](./docs/SEGURANCA.md).
- O PIN é opcional. A prova do PIN deriva do segredo da conexão; o aplicativo também limita tentativas incorretas por endereço IP.
- O host pode exigir aprovação individual antes de permitir que alguém assista.
- Nos **servidores por rede**, tudo vai lacrado com AES-256-GCM, com a chave que sai do nome e da senha da rede do Radmin (ou do convite). Quem sabe esse nome e essa senha consegue entrar, então trate-os como a senha do servidor.
- As **conversas privadas** usam uma chave só das duas pessoas (ECDH P-256 e AES-GCM). A chave pública de cada pessoa é fixada na primeira conversa; se mudar, a conversa fica bloqueada até você aceitar, e um código de segurança permite conferir com a outra pessoa.
- Os **arquivos do chat** vão cifrados, direto de PC para PC. O arquivo recebido é conferido por SHA-256, ganha a marca de "veio da internet" e nunca abre sozinho.
- A voz e o chat da **sala da rede** (fora da sala privada e dos servidores por rede) **não são criptografados pelo próprio ScreenFlow**. Em redes Radmin VPN ou Tailscale, eles contam com a proteção do túnel. Em uma LAN comum, use somente uma rede confiável.
- Senhas, PIN e convites ficam cifrados nas configurações com a proteção da conta do Windows (DPAPI). O histórico dos servidores e das conversas privadas fica cifrado neste PC.
- O chat guardado em pasta (Google Drive ou outra) fica em texto simples. Escolha um local adequado para as conversas e imagens.
- Downloads de atualizações do aplicativo são realizados por HTTPS a partir do GitHub e verificados por SHA-256 antes da instalação.

Leia a documentação de [arquitetura](./docs/ARCHITECTURE.md) antes de alterar o protocolo ou expor portas em uma rede.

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
| Testes | xUnit · GitHub Actions | Testes automatizados e smoke tests |

### Estrutura do repositório

    ScreenFlow/
    ├── .github/
    │   ├── assets/                 Banner do README
    │   └── workflows/              CI, testes e release
    ├── docs/                       Arquitetura, servidor, desenvolvimento e suporte
    ├── installer/                  Script do instalador Inno Setup
    ├── scripts/                    Download das DLLs FFmpeg
    ├── src/
    │   ├── ScreenFlow.App/          Aplicativo desktop WPF
    │   ├── ScreenFlow.Core/         Núcleo e protocolo
    │   ├── ScreenFlow.Infrastructure/ Captura, GPU, mídia, rede e dispositivos
    ├── tests/
    │   ├── ScreenFlow.Tests/        Testes automatizados do Core (rodam em qualquer SO)
    │   └── ScreenFlow.WindowsTests/ Testes do que só existe no Windows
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
| Release | Build do instalador desktop Windows e geração do arquivo SHA-256 |

Para publicar uma versão, crie uma tag no formato **vX.Y.Z** na branch principal. O workflow de release gera apenas o instalador desktop Windows e seu checksum.

## Documentação

- [Guia de uso e instalação](#instalação-e-primeiro-uso)
- [Arquitetura técnica](./docs/ARCHITECTURE.md) (com o mapa dos fluxos de dados)
- [Rede, portas e diagnóstico](./docs/REDE.md)
- [Rede privada (ScreenFlow Network): estado real, protocolo, testes e o que falta](./docs/REDE-PRIVADA.md)
- [Segurança](./docs/SEGURANCA.md)
- [Central de notificações](./docs/NOTIFICACOES.md)
- [Chamadas privadas](./docs/CHAMADAS.md)
- [Controle remoto do PC](./docs/CONTROLE-REMOTO.md)
- [Testes](./docs/TESTES.md)
- [Plano de melhorias](./docs/PLANO-DE-MELHORIAS.md)
- [Desenvolvimento e compilação](./docs/DEVELOPMENT.md)
- [Decisões técnicas](./docs/TECHNICAL_DECISIONS.md)
- [Solução de problemas](./docs/TROUBLESHOOTING.md)
- [Notas da versão 1.8.0](./docs/NOTAS-1.8.0.md) (em revisão)
- [Notas da versão 1.7.8](./docs/NOTAS-1.7.8.md)
- [Notas da versão 1.6.0](./docs/NOTAS-1.6.0.md) (cargos, chat, janela única, controle remoto)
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

Desenvolvido por **KaykyFerro**. O repositório oficial agora é o de **Morfy3D**.

- Repositório: [github.com/Morfy3D/ScreenFlow](https://github.com/Morfy3D/ScreenFlow)
- Releases: [versões e downloads](https://github.com/Morfy3D/ScreenFlow/releases)
- Problemas e sugestões: [GitHub Issues](https://github.com/Morfy3D/ScreenFlow/issues)

<p align="center">
  <sub>ScreenFlow · sua tela, seu áudio, sua sala.</sub>
</p>
