# Testes

O que existe, como rodar e o que cada ambiente consegue provar. A lista do que ainda precisa de PCs reais está em
[ROADMAP.md](ROADMAP.md) ("Ainda não testado") e, para a 1.8.0, em [NOTAS-1.8.0.md](NOTAS-1.8.0.md).

## Projetos de teste

| Projeto | Alvo | Onde roda |
|---|---|---|
| `tests/ScreenFlow.Tests` | `net10.0`, só referencia o `ScreenFlow.Core` | Linux, macOS e Windows. Protocolo, FEC e remontagem, cifra, handshake (`host-auth-v1`), sala, chamadas, notificações, controle remoto, firewall (as regras), configurações, atualizador, servidor de ponta a ponta em 127.0.0.1 |
| `tests/ScreenFlow.WindowsTests` | `net10.0-windows10.0.26100.0`, referencia Core e Infrastructure | Só no Windows: mixer, sons do app, supressão de ruído, clipes, camada de fundo da câmera, hub de servidores públicos |

## Rodar no Linux (ou macOS)

Precisa só do SDK do .NET 10; nem o FFmpeg nem o Windows são necessários.

```bash
dotnet test tests/ScreenFlow.Tests -c Release
# um teste ou uma classe:
dotnet test tests/ScreenFlow.Tests -c Release --filter "FullyQualifiedName~CallTests"
```

`dotnet test ScreenFlow.sln` no Linux tenta compilar os projetos do Windows (a compilação cruzada funciona por causa do
`EnableWindowsTargeting` em `Directory.Build.props`), mas os testes de `ScreenFlow.WindowsTests` não executam fora do Windows.
Para o dia a dia, rode só o projeto `ScreenFlow.Tests`.

## Rodar no Windows

```powershell
./scripts/fetch-ffmpeg.ps1
dotnet test ScreenFlow.sln --configuration Release
```

## CI do Windows (`.github/workflows/windows-build.yml`)

Roda no `windows-latest` em push e pull request para a `main` e sob demanda. Em ordem:

1. restauração, **checagem de pacotes NuGet vulneráveis** (falha se houver algum, direto ou transitivo), build Release;
2. `dotnet test ScreenFlow.sln` (os dois projetos de teste);
3. publicação autocontida do app (`win-x64`);
4. instalação da placa de som virtual VB-CABLE (se falhar, a parte do som do autoteste é pulada e o resumo avisa);
5. **teste de fumaça** com `ScreenFlow.exe --diagnostico` (confere que o FFmpeg carregou);
6. **autoteste** com `--autoteste`;
7. **capturas** de todas as telas com `--capturas`;
8. instalador (Inno Setup) e os artefatos `ScreenFlow-capturas` e `ScreenFlow-win-x64` (14 dias).

Uma execução nova no mesmo branch cancela a anterior. Para ver os resultados, abra a execução em **Actions** e baixe os
artefatos; os avisos do autoteste (`Pulado` e `Aviso`) aparecem no resumo.

## Autoteste e capturas

```powershell
ScreenFlow.exe --autoteste                      # relatório em %LOCALAPPDATA%\ScreenFlow\logs\autoteste-*.txt, código 0 se passar
ScreenFlow.exe --capturas C:\ScreenFlow-Capturas
ScreenFlow.exe --diagnostico
```

- **`--autoteste`** (`App/Services/SelfTest*.cs`): festa de música em 127.0.0.1 com os controles de quem assiste, sala da rede
  (chat, voz, fotos e imagens), governança e controle do PC, e o som do PC por app (só com placa de som e Windows 10 2004+).
  O que o runner não consegue é marcado `Pulado` ou `Aviso`, não como sucesso. Detalhes em
  [DEVELOPMENT.md](DEVELOPMENT.md).
- **`--capturas <pasta>`**: salva uma imagem de cada tela do app com dados de exemplo e configurações descartáveis (é o que o
  CI publica em `ScreenFlow-capturas`). Serve para ver a interface sem abrir o app em um PC com tela; não prova que o
  comportamento está certo.
- **`--diagnostico`**: veja [REDE.md](REDE.md).

## O que cada ambiente prova

| Ambiente | O que prova | O que não prova |
|---|---|---|
| **Testado na nuvem (Linux)** | A lógica do Core: formatos e limites do protocolo, FEC, remontagem, cifra e handshake, estado da sala, chamadas (máquina de estados, convites, cifra, anti-repetição), notificações (dedupe, agrupamento, política, persistência cifrada), controle remoto (regras, pedidos), regras do firewall e do instalador (texto), configurações, simulações do controle adaptativo, medições de alocação | Qualquer coisa que use Windows, GPU, som, janela ou rede real. O IPv6 não existe lá (`Socket.OSSupportsIPv6` falso) |
| **Validado pelo CI Windows** | Compila e passa nos testes dos dois projetos; o app publicado abre, carrega o FFmpeg, passa o autoteste e desenha todas as telas; o instalador compila. Som real só com o VB-CABLE | Hardware real: GPU e encoders de verdade, vários monitores, Bluetooth, microfone, toast do Windows com o app instalado, UAC, o firewall e o NAT de outro PC, redes Radmin e Tailscale |
| **Depende de hardware ou de dois PCs** | (Nenhum teste automático) Transmissão e visualização entre dois PCs, qualidade adaptativa em rede real, chamadas com microfone e som, controle remoto de verdade, handshake entre versões, instalação por cima de uma 1.7.x, atualização por release real, IPv6 em Windows | Tudo o que foi listado em [NOTAS-1.8.0.md](NOTAS-1.8.0.md) e no [ROADMAP.md](ROADMAP.md) continua sem teste até alguém rodar em PCs reais |

O roteiro manual com dois PCs está em [DEVELOPMENT.md](DEVELOPMENT.md) ("Testar com dois PCs").

### Rede privada

Os testes de `tests/ScreenFlow.Tests/PrivateNetwork` rodam dois nós reais por UDP em loopback (com o dispositivo de pacotes
simulado), servidores STUN e IGD falsos e entradas de diagnóstico fabricadas. Para rodar só eles:

```
dotnet test tests/ScreenFlow.Tests --filter "FullyQualifiedName~PrivateNetwork"
```

Eles **não** provam NAT, CGNAT, UPnP, firewall, desempenho nem o modem real de ninguém. O que só o Windows prova roda no CI:

- `tests/ScreenFlow.WindowsTests` (pipe de comando com ACL, conferência do Wintun, estruturas do IP Helper);
- o passo **Self-test** (`ScreenFlow.exe --autoteste` com `SCREENFLOW_REQUIRE_WINTUN=1`, no runner como administrador): cria o
  adaptador Wintun, confere endereço, MTU, rotas e tráfego, e instala, usa, mata e remove o **serviço** de verdade; também roda o app
  como **processo sem administrador** (token restrito emulado, `--autoteste-cliente-rede`) falando com o serviço, porque o app real
  não é elevado e o runner é;
- o passo **Check the private network service payload**, que lista `artifacts/publish/rede` e falha se faltar `wintun\wintun.dll`;
- o passo de testes usa `--blame-hang-timeout 5m`: se um teste de pipe ou de serviço travar, o CI diz qual, em vez de ficar parado.

A lista do que continua sem teste (dois PCs, NAT/CGNAT/UPnP reais, desempenho, modem real) está em [REDE-PRIVADA.md](REDE-PRIVADA.md).

O projeto do app (WPF) também **compila** no Linux com `dotnet build src/ScreenFlow.App -p:EnableWindowsTargeting=true`. Isso só
confere que o código fecha; não roda nada do Windows.
