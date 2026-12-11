# ScreenFlow Network (rede privada P2P)

Uma rede virtual privada criada dentro do ScreenFlow, entrada por convite (`screenflow://network/join/<token>`), sem Radmin,
Tailscale, ZeroTier nem Hamachi. Este documento diz **o que existe de verdade, onde foi testado e o que ainda não existe**.
Nada aqui deve ser lido como "funciona na sua casa": a parte que depende de modem, operadora e Windows real ainda não foi
rodada.

## Estado

| Parte | Estado | Onde foi provado |
|---|---|---|
| Endereçamento (prefixo escolhido sem conflito, 20 membros, concessão estável) | Pronto | Testes (Linux e CI Windows) |
| Handshake `SF-NET-v1`, túnel cifrado, anti-repetição, troca de chaves | Pronto | Testes, inclusive com pacotes adulterados |
| Convites assinados, expiram, uso único ou limitado, revogáveis | Pronto | Testes |
| Aprovação manual, revogação, pausa, ACL entre convidados | Pronto | Testes de ponta a ponta (UDP em loopback) |
| Roteamento só do prefixo (sem rota padrão, sem a LAN do host) | Pronto **na lógica** (`PacketRouter`) | Testes. A rota real no Windows não existe ainda |
| STUN (classificação do NAT), UPnP IGD, diagnóstico de CGNAT/NAT/IPv6 | Pronto **contra servidores simulados** | Testes com STUN e IGD falsos. Nenhum roteador real foi consultado |
| Tutorial por roteador (genérico e Claro + ZTE ZXHN F6600P) e ilustrações | Pronto (dados e imagens) | Testes dos dados. **Não há tela no app ainda** |
| Adaptador virtual (Wintun) e serviço do Windows | **Não existe** | — |
| Persistência: identidade cifrada (DPAPI no app), host, convites, membros e redes do convidado (`NetworkStore`) | Pronto **na biblioteca**; nada no app chama ainda | Testes, inclusive reiniciar host e convidado e o membro voltar sem o convite |
| Endereços candidatos do convite (`CandidateGatherer`) | Pronto (função pura + enumeração das interfaces) | Testes. O endereço do STUN fica de fora de propósito |
| Deep link: analisador seguro e canal entre a 2ª e a 1ª cópia do app | Pronto e testado | Testes (Linux). **Não está ligado ao app nem registrado no instalador**, de propósito: sem a tela que trata o convite, um `screenflow://` abriria o app e não faria nada |
| Tela "Rede" no app, registro do protocolo no instalador | **Não existe** | — |
| Hole punching / "NAT Traversal direto" | **Não existe** | — |
| Relay | **Não existe** (decisão: fora desta etapa) | — |

Consequência prática: hoje há uma biblioteca (`src/ScreenFlow.Core/PrivateNetwork`) que dois nós falam entre si por UDP, com
o dispositivo de pacotes simulado. Ela ainda não cria uma placa de rede no Windows, então o ScreenFlow não consegue usá-la
para transmitir.

## O que a rede faz (e o que nunca faz)

- Topologia **host e convidados**. O host é o único ponto de entrada; convidados não falam com convidados, a menos que o host
  libere (`ReachPeers`) **nos dois lados**.
- É uma rede roteada. **Só o prefixo virtual** passa pelo túnel. Não troca a rota padrão, não expõe a rede doméstica do host e
  não encaminha a internet de ninguém.
- O prefixo (`10.x.y.0/24` por padrão) é sorteado em 10/8 fugindo do que o PC já usa, de 169.254/16, 100.64/10 (CGNAT), 26/8
  (Radmin) e de faixas comuns de modem. Se o convidado já usa o prefixo, a entrada é recusada com motivo claro.
- O host é sempre `.1`. Cada membro mantém o mesmo endereço enquanto não for removido.

## Protocolo `SF-NET-v1`

Composto só com primitivas padrão do .NET. **Não é WireGuard nem Noise** e não é compatível com eles (o .NET não tem X25519
nem BLAKE2s). Não inventa criptografia, mas **a composição em si precisa de revisão criptográfica externa** antes de ser
tratada como segura.

1. **Hello** (convidado → host, 104 bytes): versão, índice do remetente, chave efêmera ECDH P-256 e **MAC1**, uma
   etiqueta calculada com a chave pública do host. O host descarta sem fazer nenhuma conta cara se o MAC1 estiver errado ou se
   o IP de origem estourar o limite (balde de 8, 1 por segundo, 4096 origens). A tabela de handshakes pela metade tem teto de
   256 entradas e 10 s.
2. **Reply**: chave efêmera do host e assinatura ECDSA P-256 sobre a transcrição. O convidado confere contra a chave do host
   que veio **dentro do convite**: um impostor não passa.
3. **Join** (cifrado): chave pública do convidado, assinatura dele e a credencial do convite (id + segredo de 128 bits).
4. **Result** (cifrado): aceito, pendente de aprovação ou recusado. Todo problema de convite (inexistente, vencido, gasto,
   revogado) dá a **mesma resposta**, para o convite não ser sondado.
5. Chaves de transporte por HKDF-SHA256 sobre a transcrição; dados em AES-256-GCM com contador de 64 bits e janela de
   repetição de 2048. Troca de chaves após 5 min ou 2^28 mensagens (só quem iniciou propõe) e recusa de chaves com mais de
   10 min.

Pacote de dados: `[5][índice u32][contador u64][AES-GCM(tipo ‖ carga) + tag de 16]`.
MTU interna 1300: o maior datagrama de mídia do ScreenFlow (1226) vira 1378 bytes na rede, que cabe em PPPoE (1492). Os
datagramas da sala acima disso seriam fragmentados em IP.

**Caminho real.** O campo de caminho só vira "IPv4 direto" ou "IPv6 direto" depois que chega um pacote autenticado por
aquele caminho. Não existe "NAT Traversal direto" nem "Relay" no código porque nenhum dos dois foi implementado.

## Convites

Um convite é um bloco binário assinado pelo host (`SFN1`): rede, chave do host, endereços candidatos (assinados), id e segredo
do convite, validade (até 30 dias) e se exige aprovação. O host guarda só o **hash** do segredo. O link só é aceito se for
exatamente `screenflow://network/join/<token>` com token base64url, sem campos extras. Convites podem ter de 1 a 100 usos e
são revogáveis um a um ou todos de uma vez.

## Diagnóstico de caminho

- **STUN** (RFC 5389) consulta dois servidores **pelo mesmo socket** e classifica o mapeamento: sem NAT (o endereço de fora é o
  local), independente do destino, dependente do destino (NAT simétrico) ou desconhecido.
- **UPnP IGD**: descobre por SSDP, valida a resposta, só aceita URL de controle no mesmo host do roteador, cria um mapeamento
  UDP com nome "ScreenFlow Network", **confere** com `GetSpecificPortMappingEntry`, renova na metade da concessão e remove ao
  fechar.
- O relatório tem **nível de certeza** (alta, média ou baixa) em cada achado. A regra de alcançável da internet é
  estrita: IPv4 público **e** mapeamento confirmado (ou o PC com o IP público direto). IPv6 global **não** conta como
  alcançável sem um teste de fora. CGNAT detectado nunca recebe a recomendação de abrir porta: o app diz que isso não
  resolve e sugere IPv6, IPv4 público pela operadora ou relay.
- **Limite importante:** o CGNAT só é detectado pelo endereço WAN que o roteador informa via UPnP (100.64.0.0/10). Sem UPnP
  o STUN só enxerga o lado de fora e o app **não confirma nem descarta** CGNAT (há teste para isso); nesse caso o relatório
  diz que não sabe e mostra como conferir no modem.
- O relatório expõe o IP público só mascarado (`PublicIpv4Masked`).

## Tutorial por roteador

`RouterGuides` tem um guia genérico e o perfil `claro-zte-f6600p` (Claro Fibra + ZTE ZXHN F6600P). Os textos são dados (JSON),
então podem ser corrigidos sem recompilar, e os passos mostrados dependem do diagnóstico real da pessoa: quem está em CGNAT
não vê "encaminhar porta". As imagens são **ilustrações originais** (`src/ScreenFlow.App/Assets/Guides`, geradas por
`scripts/make-guide-art.py`), cada uma com o aviso "não é uma captura do seu modem". O guia nunca manda usar DMZ, desligar o
firewall nem informar a senha do modem, e o comando de firewall que ele mostra recusa portas abaixo de 1024.

O perfil da ZTE descreve os caminhos de menu pelo que se sabe do modelo; **não foi conferido em um F6600P real**, e o nome dos
menus varia com a versão do firmware. O texto do guia diz isso (`Variation`) e que o ScreenFlow nunca pede a senha do painel.

## Modelo de ameaças

| Ameaça | Defesa | Provado por |
|---|---|---|
| Alguém na internet manda pacotes ao host | MAC1 antes de qualquer conta cara, limite por IP, teto de handshakes pela metade | Teste de enxurrada de Hello |
| Impostor se passa pelo host | Chave do host vem no convite e assina a transcrição | Teste de host impostor |
| Convite vazado ou reutilizado | Uso limitado, validade, revogação, aprovação opcional, hash no host | Testes de convite |
| Convidado revogado continua falando | Revogação derruba o túnel e as chaves | Teste de revogação no meio da sessão |
| Convidado forja o IP de outro | O IP de origem precisa ser o do próprio membro | Testes do roteador |
| Convidado alcança a LAN do host ou outro convidado | Tudo fora do prefixo é descartado; entre convidados só com `ReachPeers` nos dois | Testes de roteamento e de ACL |
| Repetição ou adulteração de pacote | Janela de 2048 e AES-GCM | Testes de pacote repetido e adulterado |
| Ponto de curva inválido na rede | Rejeitado sem exceção, em Linux e Windows | Teste de ponto fora da curva (ver abaixo) |
| Troca de versão | Hint de incompatibilidade claro, sem timeout mudo | Teste de versão incompatível |

Fora do modelo: quem controla o PC do host, um host malicioso (o convidado só confia no que o convite disse), análise de
tráfego (o tamanho dos pacotes aparece) e ataques à implementação do .NET.

## Testes

Rodam no Linux e no CI do Windows (`windows-build.yml`), e **só aí**. Em 11/12/2026, 141 testes da rede privada, dentro de uma
suíte de 1413 que passa igual no Linux e no CI do Windows (commit `d4277db`), incluindo:

- dois nós reais por UDP em loopback: entrada, tráfego nos dois sentidos, reconexão depois de queda de rede, rekey, 20
  convidados e a recusa do 21º, aprovação e recusa, revogação, rede pausada e fechada, saída do convidado;
- ataques: pacote lixo, repetido, adulterado, de origem trocada, enxurrada de Hello, versão incompatível;
- STUN e UPnP contra servidores falsos (inclusive respostas malformadas, URL de controle em outro host e XML hostil);
- o diagnóstico de CGNAT, NAT duplo, IPv6 e firewall a partir de entradas fabricadas;
- os dados do tutorial;
- persistência: identidade que não pode ser recuperada **não é substituída em silêncio** (trocar a chave do host invalidaria a
  rede), arquivos corrompidos ou parciais viram "sem dados" em vez de exceção, e host e convidado reiniciados se reencontram
  com o mesmo endereço, sem o convite, enquanto o convite de uso único continua gasto e o membro revogado não volta;
- deep link: link só vale se for o **único** argumento e exatamente `screenflow://network/join/<token>` (aspas e opções dentro
  do endereço são recusadas); o canal ignora lixo e mensagens grandes e continua funcionando;
- candidatos: IPv6 estável antes do temporário, nada de Radmin/Tailscale/loopback/link-local/6to4/Teredo, UPnP só com
  endereço público (CGNAT não vira "endereço de contato").

**O que o CI do Windows achou e o Linux não** (dois casos):

1. Mensagem grande no canal do deep link: o servidor descarta e fecha o pipe com dados não lidos, e no Windows o `Write`
   síncrono do cliente lança `IOException` (no Linux o buffer do socket absorve). O produto já se comportava certo; o teste é
   que presumia o contrário.
2. Ao importar um ponto fora da curva P-256 o CNG lança
`PlatformNotSupportedException` e o OpenSSL lança `CryptographicException`. O código só tratava a segunda, então no Windows um
Hello com MAC1 válido e chave efêmera inválida escaparia como exceção. Corrigido com teste determinístico
(`Off_curve_ephemeral_key_is_rejected_without_throwing_on_any_platform`).

### O que **não** foi testado

- Qualquer NAT, CGNAT, UPnP ou firewall **reais**. O container onde isto foi escrito não tem como reproduzi-los.
- Wintun, serviço, rotas, IPC e instalador (não existem).
- Desempenho: não há medição de vazão, latência ou CPU com tráfego de transmissão.
- Dois PCs em redes diferentes, IPv6 real, o Claro + ZTE F6600P real.
- Revisão criptográfica externa.

## O que falta para a primeira rede funcionar de ponta a ponta

1. `WintunAdapter : IPacketDevice` (endereço, MTU e rota **só do prefixo**, com teste de que a rota padrão não mudou).
2. Serviço do Windows com IPC por pipe nomeado restrito ao usuário interativo; regras de firewall só para o executável do
   serviço, removidas na desinstalação; `wintun.dll` baixada no CI com conferência da assinatura Authenticode e de um hash.
3. Tela "Rede" no estilo do app (criar, entrar, membros com estado e caminho reais, aprovar, revogar, pausar, fechar,
   diagnóstico, tutorial, exportar diagnóstico) e a terceira opção em `NetworkPreference`.
4. Registro do protocolo `screenflow://` no instalador (`HKCU\Software\Classes\screenflow`), **junto** com a tela que trata o
   convite.
5. Respostas STUN no mesmo socket do túnel (hoje a sonda usa um socket próprio, então a porta que ela vê não é a do túnel).
6. Ligar o que já existe no app: `NetworkStore` com o `WindowsSecretProtector`, `CandidateGatherer` + `PortMapper` no
   convite, `DeepLink`/`DeepLinkChannel` em `App.xaml.cs` (e ignorar as outras opções da linha de comando quando o app é
   aberto por um link).
7. Hole punching com rendezvous e um simulador de NAT nos testes. Um NAT simétrico tem de terminar em "Desconectado /
   precisa de relay", nunca em "direto". Só então entra "NAT Traversal direto" na interface.
8. Medições de desempenho e a revisão de segurança final.
