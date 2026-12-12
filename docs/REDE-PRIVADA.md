# ScreenFlow Network (rede privada P2P)

Uma rede virtual privada criada dentro do ScreenFlow, entrada por convite (`screenflow://network/join/<token>`), sem Radmin,
Tailscale, ZeroTier nem Hamachi. Este documento diz **o que existe de verdade, onde foi testado e o que ainda não existe**.
Nada aqui deve ser lido como "funciona na sua casa": a parte que depende de modem, operadora e Windows real ainda não foi
rodada.

## Estado

Legenda: **Provado no CI do Windows** = rodou no runner `windows-latest` (Windows Server 2025, administrador), com o que o log do
CI mostra. **Só teste automático** = passa nos testes (Linux e CI), mas nada real foi exercitado. **Não visto rodando** = compila
e os testes passam, mas ninguém abriu isso numa tela de verdade.

| Parte | Estado | Onde foi provado |
|---|---|---|
| Endereçamento (prefixo sem conflito, 20 membros, concessão estável) | Pronto | Só teste automático |
| Handshake `SF-NET-v1`, túnel cifrado, anti-repetição, troca de chaves, sessão segura após descartar | Pronto | Só teste automático, inclusive com pacotes adulterados |
| Convites assinados, expiram, uso único ou limitado, revogáveis | Pronto | Só teste automático |
| Aprovação, revogação, pausa, ACL entre convidados | Pronto | Testes de ponta a ponta (UDP em loopback) |
| Roteamento só do prefixo (sem rota padrão, sem a LAN do host) | Pronto | Lógica: testes. **Rotas reais: provado no CI do Windows** (ver "Adaptador") |
| Adaptador virtual (Wintun 0.14.1, DLL com hash e assinatura conferidos) | Pronto | **Provado no CI do Windows** (autoteste, ver abaixo) |
| Serviço do Windows (SYSTEM), instalação elevada pelo app, canal de comando por pipe com ACL | Pronto | Testes + autoteste no CI do Windows (ver abaixo): instala, abre uma rede **como anfitrião**, cria convite, recusa conta fora da lista, sobrevive a um kill e remove. **Entrar como convidado pelo serviço e pelo adaptador não foi exercitado em nenhuma máquina** |
| Tela "Rede privada" (criar, entrar, convites, membros, diagnóstico, guia, exportar) | Pronto | **Aberta no CI do Windows** (as capturas `60-` e `61-` são geradas com dados de exemplo e a etapa passa), **mas ninguém olhou o resultado nem usou a tela com um serviço de verdade.** A lógica tem teste |
| Deep link `screenflow://` (analisador, canal entre cópias, registro no instalador) | Pronto | Analisador e canal: testes. Registro no instalador: teste de texto. **Nunca abri um link de verdade** |
| Instalador: protocolo `screenflow://`, tarefa opcional, remoção elevada do serviço | Pronto | Testes de texto do script; **o Inno Setup compila o script no CI e leva `rede\` e `wintun\` para dentro do instalador**. A instalação e a desinstalação reais (inclusive o clique no UAC) não foram exercitadas |
| STUN, UPnP IGD, diagnóstico de CGNAT/NAT/IPv6/firewall (e o endereço IPv4 público que a pessoa pode informar) | Pronto **contra servidores simulados** | Testes com STUN e IGD falsos. **Nenhum roteador, NAT ou CGNAT real foi consultado** |
| Guia por modelo (genérico e Claro Fibra + ZTE ZXHN F6600P) e ilustrações | Pronto (dados, imagens e tela) | Testes dos dados. **Não conferido num F6600P real** |
| Persistência (`NetworkStore`: identidade cifrada, host, convites, membros) | Pronto | Só teste automático |
| P2P com ICE (RFC 8445), STUN no socket do túnel (RFC 8489), checagens com prioridade, nomeação com histerese, consentimento (RFC 7675) | Pronto | Testes com **simulador de NAT** (cone, restrito, simétrico, CGNAT, NAT duplo, IPv6 com firewall) e UDP real em loopback. **Nenhum NAT real atravessado** |
| TURN (RFC 8656) como último recurso, IPv4↔IPv6, várias regiões com troca rápida, dados cifrados de ponta a ponta | Pronto | Simulador + alocação real num **coturn 4.6 local** (credencial válida, vencida e errada; peers privados recusados). **Relay pela internet não testado** |
| Sinalização (`ScreenFlow.Rendezvous`, WebSocket, sinais assinados, limites, credenciais TURN temporárias) | Pronto | Testes do hub e de ponta a ponta; pilha Docker + Caddy (TLS) + coturn rodada **numa só máquina**. Servidor público: **não existe**, cada um sobe o seu ([REDE-PRIVADA-SERVIDOR.md](REDE-PRIVADA-SERVIDOR.md)) |
| PCP (RFC 6887) e NAT-PMP (RFC 6886) antes do UPnP, com renovação e remoção | Pronto | Gateway falso nos testes. **Nenhum roteador real** |
| Tela: mapeamento pedido × confirmado, WAN público × CGNAT, alcance de fora comprovado × não comprovado, relay nunca mostrado como direto | Pronto | Textos com teste (`NetworkTexts`). **Tela não vista rodando** |
| `screenflow-netbench` (RTT, jitter, perda, vazão por um caminho P2P real) | Pronto | Rodado no mesmo PC (loopback e via `wss://localhost`). **Não rodado entre dois PCs** |

Consequência prática: no PC onde o serviço estiver instalado e um host abrir a rede, os outros PCs que entrarem por convite
recebem um adaptador virtual e enxergam o anfitrião pelo IP dele na rede (`10.x.y.1`). O ScreenFlow trata essa rede como uma rede
local comum (aparece como "rede local" nas listas de redes, não como um tipo próprio). **Dois PCs de verdade em casas diferentes
ainda não foram testados.** Com um servidor de sinalização configurado na rede (convite `SFN2`), o convidado também tenta P2P
(ICE) em paralelo com os endereços do convite; quem estiver atrás de CGNAT ou NAT simétrico dos dois lados só conecta pelo
relay TURN desse servidor, e a tela mostra isso como relay. Sem servidor, vale o comportamento antigo: só os endereços do
convite (LAN, IPv4/IPv6 alcançável, Radmin/Tailscale).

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

**Caminho real.** O campo de caminho só vira "IPv4 direto", "IPv6 direto" ou "relay" depois que chega um pacote autenticado por
aquele caminho. Relay nunca aparece como direto (o texto diz "não é direto"). O ICE só **sugere** endereços: o túnel continua
decidindo pelo pacote autenticado, e um servidor de sinalização ou de relay não consegue se passar por um dos lados (ver
"P2P").

## Adaptador, serviço e instalação

O túnel precisa criar uma placa de rede virtual, e isso exige administrador. Em vez de rodar o ScreenFlow inteiro elevado para
isso (ele já pede administrador por outros motivos, mas misturar os dois dá ao serviço mais poder do que ele precisa), a parte
privilegiada é um **serviço do Windows pequeno** (`ScreenFlow.NetworkService`), e o app conversa com ele por um pipe.

- **Adaptador:** Wintun 0.14.1 (WireGuard LLC), carregado só depois de conferir o **hash SHA-256 fixado no código** e a **assinatura
  Authenticode** (emissor "WireGuard LLC"). O CI baixa o zip oficial, confere o hash do zip e o da `wintun.dll` e a assinatura, e
  falha se algo não bater (`scripts/fetch-wintun.ps1`). A licença do Wintun (binários pré-compilados) exige redistribuir o arquivo
  **sem alterações**, com a licença junto, usando só a API pública: `docs/TERCEIROS.md` registra isso. O nome do adaptador é
  "ScreenFlow Network" e o GUID é fixo, para o Windows reconhecer sempre a mesma rede.
- **Endereço, MTU e rotas:** o adaptador recebe só o endereço do membro no prefixo (`/24` por padrão), sem gateway, e o MTU IPv4
  efetivo de **1300** (o `NetworkInterface.Mtu` do .NET mostra o MTU do enlace, 65535 no Wintun; o valor que vale é o `NlMtu`, lido
  por `GetIpInterfaceEntry`). **Nenhuma rota padrão é criada nem alterada.**
- **Instalação:** só um passo exige administrador, e ele é um clique dentro do app ("Ativar a rede privada"): o app abre a si
  mesmo elevado (UAC) com `--instalar-rede --usuario <SID>`. O serviço é copiado para `%ProgramFiles%\ScreenFlow Network\` (só
  administradores escrevem lá: um serviço SYSTEM **nunca** roda de uma pasta que um usuário comum altera), os dados ficam em
  `%ProgramData%\ScreenFlow\Network` (SYSTEM e Administradores), cria-se **uma** regra de firewall de entrada (UDP, só para o executável
  do serviço) e o serviço é registrado com reinício automático em falha. Qualquer falha desfaz o que já foi feito.
- **Quem manda no serviço:** só a conta que fez a instalação (a lista de SIDs fica no `service.json`; só SIDs de pessoa são
  aceitos, nunca "Todos" nem "Usuários"). O pipe nega a rede, a primeira instância é criada com `FirstPipeInstance` (ninguém
  "reserva" o nome antes), o servidor confere o SID de quem chamou **depois de ler o primeiro quadro** (a personificação só
  funciona depois da leitura) e o app confere, antes de falar, se o processo do outro lado do pipe é mesmo o executável do serviço
  registrado. O serviço **valida cada pedido** (faixa dentro de 10/8, /8 a /30, sem colidir com as redes do PC; porta 0 ou 1024-65535;
  tamanho do texto; validade e usos do convite) e nada vem em texto de linha de comando.
- **Uma rede por vez** (anfitrião **ou** convidado).
- **Desinstalar:** o desinstalador do ScreenFlow pede a permissão do Windows e roda `ScreenFlow.exe --remover-rede`, que apaga o
  serviço, a regra de firewall, o adaptador e a pasta de programas (e os dados, a menos que se peça para mantê-los). Se a
  pessoa recusar, ou se a desinstalação for silenciosa, o serviço **fica** e a mensagem mostra como tirá-lo (`sc delete`).

**Riscos que continuam:**

1. A cópia elevada lê os arquivos da pasta do app, que é gravável pelo usuário (instalação por usuário). Um programa malicioso
   que já rode na conta da pessoa poderia trocá-los antes do clique de confirmação. O serviço em si fica protegido depois de
   instalado, mas a **instalação** confia no que está na pasta do app. Binários **sem assinatura digital** (o SmartScreen avisa).
2. Depois de reiniciar o PC, a rede do anfitrião **não reabre sozinha** (decisão de segurança: abrir portas é uma ação da pessoa).
3. A composição do handshake precisa de revisão criptográfica externa (ver acima).

## Convites

Um convite é um bloco binário assinado pelo host (`SFN1`): rede, chave do host, endereços candidatos (assinados), id e segredo
do convite, validade (até 30 dias) e se exige aprovação. O host guarda só o **hash** do segredo. O link só é aceito se for
exatamente `screenflow://network/join/<token>` com token base64url, sem campos extras. Convites podem ter de 1 a 100 usos e
são revogáveis um a um ou todos de uma vez.

## P2P: ICE, STUN, TURN e sinalização

Implementação própria em C# gerenciado (`src/ScreenFlow.Core/PrivateNetwork/Ice`), seguindo as RFCs. Por que não uma biblioteca:
o túnel `SF-NET-v1` já tem socket, criptografia e autenticação próprios; o ICE aqui só precisa achar e manter um par de
endereços **no mesmo socket do túnel** (para a porta que o STUN vê ser a do túnel), sem DTLS/SRTP. SIPSorcery traria a pilha
WebRTC inteira e libjuice exigiria binário nativo e um segundo socket. O que foi implementado é o subconjunto necessário e
tem teste para cada regra.

- **Um socket só** (`IceTransport`): túnel, STUN, checagens ICE e TURN dividem a mesma porta UDP; os pacotes são separados pelo
  primeiro byte e por uma tabela de rotas. Pacote do túnel de origem desconhecida é descartado.
- **Candidatos:** host (sem Radmin/Tailscale/loopback/link-local/Teredo/6to4), server-reflexive pelo STUN, porta mapeada
  (PCP/NAT-PMP/UPnP) só se o roteador confirmou **e** o WAN dele é público, e relay TURN. As alocações TURN de várias regiões
  correm em paralelo; depois da primeira que dá certo as demais têm 750 ms, e as que falham são liberadas.
- **Papéis:** convidado controla (*controlling*), host é controlado. Checagens com prioridade RFC 8445, ritmo de 20 ms,
  retransmissão de 200 ms, `USE-CANDIDATE` e resolução de conflito de papel.
- **Escolha do caminho:** direto antes de relay, depois menor RTT. Trocar de par exige ganho de 30% **e** 15 ms, em 3 amostras
  seguidas (histerese, para não ficar pulando). Pares de reserva continuam sendo sondados a cada 10 s.
- **Consentimento** (RFC 7675): a cada 5 s; sem resposta por 30 s o par cai.
- **Sinalização** (`ScreenFlow.Rendezvous`, protocolo v1): WebSocket, mensagens JSON de no máximo 8192 bytes. O host prova a
  chave assinando o nonce do servidor; a sala é derivada da chave (ninguém ocupa a sala de outro host). O convidado pede a sala
  que está no convite. O servidor só repassa sinais **dentro da mesma sala**, com limite por conexão, por IP e global,
  ping/pong e tempo ocioso de 75 s. **Nunca passa mídia nem pacotes do túnel.**
- **Sinal ICE** (`SFI1`): candidatos e credenciais ICE temporárias, assinados pela chave de quem manda (ECDSA) e, do lado do
  convidado, autenticados com o HMAC do convite (sem gastar um uso). Validade de ±2 min e proteção contra repetição. O servidor
  pode atrasar ou descartar sinais, mas não pode forjá-los.
- **TURN** (RFC 8656): credenciais REST temporárias (`use-auth-secret` do coturn), entregues pelo rendezvous; permissões só para
  o endereço do outro lado. O relay carrega pacotes `SF-NET-v1` já cifrados.
- **Entrada do convidado:** os endereços do convite são tentados **na hora**; o P2P corre em paralelo e seus endereços entram na
  mesma rodada quando ficam prontos. O primeiro caminho que responde com handshake válido vence; um P2P lento não atrasa quem já
  tinha caminho (teste com P2P travado: < 5 s).
- **Compatibilidade:** convites `SFN1` (sem servidor) continuam valendo. Radmin, Tailscale e LAN continuam funcionando como
  endereços do convite; nada disso foi removido.

### Estados na tela

- **Porta UDP:** "não pedido", "pedido ao roteador sem resposta", "NÃO confirmado", "confirmada pelo roteador; WAN público;
  alcance de fora ainda não comprovado" ou "o roteador confirmou, mas o WAN dele é CGNAT/privado: ninguém de fora chega"
  (nesse caso o mapeamento é desfeito na hora, não fica abandonado).
- **Alcance de fora (anfitrião):** só "comprovado" quando um membro online chegou **direto** a partir de um endereço da
  internet (IPv4 público que não é Radmin, ou IPv6 global). Relay, LAN ou túnel de terceiros não contam.
- **P2P:** etapa (sem servidor, sinalizando, aguardando resposta, coletando, checando, conectado, falhou), tipo de NAT, relays
  disponíveis, qualidade (RTT/jitter/perda) e o problema da etapa que falhou.
- **Caminho:** bolinha verde = direto, azul = relay (texto "não é direto"), âmbar = sem caminho confirmado.

### Mapeamento de porta (PCP, NAT-PMP, UPnP)

Com a opção ligada, o anfitrião pede ao gateway padrão, nesta ordem: **PCP** (MAP, com nonce conferido), **NAT-PMP** e só então
**UPnP IGD**. O mapeamento só é mantido se o roteador confirmar e o WAN dele for público; renova na metade da concessão e é
removido (concessão 0) ao fechar a rede, mesmo depois de uma renovação que falhou. CGNAT nunca é anunciado como endereço de
contato.

### Medição (`screenflow-netbench`)

Ferramenta de linha de comando (`src/ScreenFlow.NetBench`) que mede um caminho P2P de verdade, com o mesmo ICE e o mesmo
servidor:

```bash
screenflow-netbench eco --rendezvous wss://sinal.seudominio.com.br/v1
```

No outro PC, com o convite que o primeiro imprimiu:

```bash
screenflow-netbench medir <convite> --sondas 200 --rajada-kib 4096 --json
```

Mostra o tipo de caminho (direto/relay, IPv4/IPv6), RTT mínimo/mediano/p95, jitter, perda e vazão. Códigos de saída: 64 uso,
65 convite inválido, 2 P2P falhou, 3 sem respostas.

## Diagnóstico de caminho

O botão **Testar a conexão** da tela mede a conexão deste PC **sem mexer no roteador**:

- **STUN** (RFC 5389) consulta dois servidores **pelo mesmo socket** e classifica o mapeamento: sem NAT (o endereço de fora é o
  local), independente do destino, dependente do destino (NAT simétrico) ou desconhecido. A medição usa um socket próprio, não o do
  túnel, então a porta que ela vê **não é** a do túnel (ver "O que falta").
- **UPnP IGD**, no teste, só **lê** o endereço WAN do roteador (SSDP + `GetExternalIPAddress`); sem UPnP, lê pelo NAT-PMP
  (opcode 0). Nunca cria mapeamento no teste. Quem cria a rede pode ligar **"Pedir ao roteador para abrir a porta sozinho
  (PCP, NAT-PMP ou UPnP)"** (ver "Mapeamento de porta"); no UPnP o mapeamento é **conferido** com `GetSpecificPortMappingEntry`.
  A resposta do roteador é validada (a URL de controle tem de ser do mesmo host; XML com DTD é recusado). Desligado por padrão.
- O relatório tem **nível de certeza** (alta, média ou baixa) em cada achado. A regra de alcançável da internet é
  estrita: IPv4 público **e** mapeamento confirmado (ou o PC com o IP público direto). IPv6 global **não** conta como
  alcançável sem um teste de fora. CGNAT detectado nunca recebe a recomendação de abrir porta: o app diz que isso não
  resolve e sugere IPv6, IPv4 público pela operadora ou relay.
- **Limite importante:** o CGNAT só é detectado pelo endereço WAN que o roteador informa via UPnP ou NAT-PMP (100.64.0.0/10). Sem eles
  o STUN só enxerga o lado de fora e o app **não confirma nem descarta** CGNAT (há teste para isso); nesse caso o relatório
  diz que não sabe e mostra como conferir no modem.
- A tela mostra as evidências com a bolinha de certeza, a lista de "próximas ações" e o guia do modem (abaixo). **Exportar
  diagnóstico** grava um texto com o IP público **mascarado** e sem MAC, gateway nem endereços IPv6.
- **Endereço público informado pela pessoa.** Quem já encaminhou a porta UDP no modem pode digitar o IPv4 público (ou usar o que o
  teste viu, se for realmente público) ao criar a rede. Ele entra no convite, antes dos endereços de rede local, como **mais um
  caminho a tentar**: o ScreenFlow não confirma que a porta está aberta, a tela não passa a dizer "direto" por causa disso, e a
  verificação continua sendo o pacote autenticado que chega (ver "Caminho real"). Endereço de rede interna, CGNAT (100.64/10),
  loopback e afins são recusados na tela e, de novo, no serviço. **Atenção à porta:** o anfitrião tenta primeiro a UDP **47820**; se ela
  estiver ocupada, ele usa uma porta aleatória, e é essa que vai no convite junto com o endereço digitado, não a que a pessoa
  encaminhou no modem. A tela mostra a porta efetivamente usada; confira-a antes de encaminhar.
- **Exportar diagnóstico** inclui, com a rede aberta, a seção de rede: caminho, mapeamento de porta, alcance de fora e o estado
  do P2P (etapa, NAT, relays, qualidade e problemas), para dizer **em que etapa** falhou.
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
| Servidor de sinalização malicioso forja candidatos ou identidade | Sinais assinados de ponta a ponta + HMAC do convite; o túnel só aceita o handshake com a chave do convite | Testes de sinal adulterado, repetido e vencido |
| Servidor de relay lê ou altera tráfego | Relay só vê pacotes `SF-NET-v1` cifrados (AES-GCM); alteração = descarte | Testes de pacote adulterado do túnel (o mesmo pacote passa pelo relay sem mudança) |
| Repetição de sinal antigo | Validade de ±2 min e registro de sinais já vistos | Teste de sinal repetido |
| Abuso do servidor (enxurrada, mensagens grandes) | Limites por conexão, por IP e global, 8192 bytes, buffer fixo | Testes do hub |
| Relay usado para alcançar redes internas | `denied-peer-ip` no coturn para faixas privadas/CGNAT/loopback/link-local | Alocação real no coturn 4.6 local |
| **Uso de banda do TURN por quem conhece a sala** | A sala (hash da chave do host) está em todo convite, inclusive revogados; quem a souber obtém credencial TURN enquanto o host está online. **Não** entra na rede. Mitigado por validade curta, cotas e `max-bps` | Risco aceito e documentado |

Fora do modelo: quem controla o PC do host, um host malicioso (o convidado só confia no que o convite disse), análise de
tráfego (o tamanho dos pacotes aparece) e ataques à implementação do .NET.

## Testes

Em 11/12/2026, o CI do Windows (`windows-build.yml`, runner `windows-latest`, administrador) passou **por inteiro** no commit
`5232b9a`: 1458 testes em `ScreenFlow.Tests` (a rede privada tem 186 desses, rodados também no Linux), 53 em
`ScreenFlow.WindowsTests`, o autoteste, as capturas de tela e o build do instalador. O que cada parte prova:

- dois nós reais por UDP em loopback: entrada, tráfego nos dois sentidos, reconexão depois de queda de rede, rekey, 20
  convidados e a recusa do 21º, aprovação e recusa, revogação, rede pausada e fechada, saída do convidado;
- ataques: pacote lixo, repetido, adulterado, de origem trocada, enxurrada de Hello, versão incompatível;
- STUN e UPnP contra servidores falsos (inclusive respostas malformadas, URL de controle em outro host e XML hostil);
- o diagnóstico de CGNAT, NAT duplo, IPv6 e firewall a partir de entradas fabricadas, a sonda de conexão e a exportação com
  endereços mascarados;
- os dados do tutorial;
- persistência: identidade que não pode ser recuperada **não é substituída em silêncio** (trocar a chave do host invalidaria a
  rede), arquivos corrompidos ou parciais viram "sem dados" em vez de exceção, e host e convidado reiniciados se reencontram
  com o mesmo endereço, sem o convite, enquanto o convite de uso único continua gasto e o membro revogado não volta;
- deep link: link só vale se for o **único** argumento e exatamente `screenflow://network/join/<token>` (aspas e opções dentro
  do endereço são recusadas); o canal ignora lixo e mensagens grandes e continua funcionando;
- candidatos: IPv6 estável antes do temporário, nada de Radmin/Tailscale/loopback/link-local/6to4/Teredo, UPnP só com
  endereço público (CGNAT não vira "endereço de contato"), e o IPv4 público informado pela pessoa só entra se for público;
- instalador e serviço (texto): o script registra `screenflow://` em HKCU com o comando exato, a tarefa da rede privada é opcional e
  **nunca** instala o serviço, o desinstalador pede elevação para `--remover-rede`, e o nome do serviço do instalador é o do código;
- `ScreenFlow.WindowsTests` (só no Windows): o pipe de comando com ACL aceita a conta listada e o servidor lê o SID de quem chamou; um
  segundo servidor não consegue tomar o nome do pipe que o serviço já tem; só SIDs de pessoa são autorizados; sem serviço instalado
  ninguém é tratado como servidor; os tamanhos das estruturas do IP Helper; e a recusa da `wintun.dll` ausente, de caminho
  relativo ou com hash diferente (mesmo com o nome certo).

**Autoteste no CI do Windows** (`ScreenFlow.exe --autoteste` com `SCREENFLOW_REQUIRE_WINTUN=1`; ausência é falha, não "pulado"):

1. *Adaptador:* o Wintun 0.14 criou o adaptador em 3,9 s; endereço `10.231.77.1/24`, MTU IPv4 efetivo 1300 (o `NetworkInterface.Mtu`
   do .NET mostra 65535, que é o do enlace), nenhum gateway; as rotas IPv4 do adaptador são só as do prefixo, do próprio endereço, do
   multicast e do broadcast; **as rotas padrão ficaram iguais às de antes**; ida (pacote de 44 bytes visto no Wintun) e volta OK;
   rajada de 500 datagramas de 1000 bytes, 500 chegaram, 0 descartados; a remoção tirou o adaptador e a rota.
2. *Serviço:* instalado em 1,2 s em `C:\Program Files\ScreenFlow Network\`, estado Running; o app falou com ele pelo pipe com ACL e
   o serviço abriu uma rede (`10.231.78.1/24`, MTU 1300, UDP 47820, adaptador presente); o convite saiu com assinatura válida e 2
   endereços; **reinstalar com um SID de outra conta** deixou o pedido da conta antiga recusado e fechou a rede e o adaptador; o
   processo foi morto à força, o Windows o reergueu (recuperação automática), o canal voltou e, num novo pedido, a rede abriu de novo
   com o adaptador presente; a remoção apagou serviço, pasta e regra de firewall e deixou as rotas padrão iguais.
   *App sem administrador* (passo acrescentado depois de um relato de PC real, ver abaixo): o autoteste roda o próprio `ScreenFlow.exe
   --autoteste-cliente-rede` com um token restrito do runner (grupo Administradores só para negar, sem privilégios, integridade
   média; `UnelevatedProcess`) e esse processo fala com o serviço pelo mesmo pipe: `administrador=False, ping=OK, estado=OK`.
   **Isso não é um usuário comum de verdade**: é uma emulação feita a partir de um token elevado, e não passa pelo UAC nem tem o token
   filtrado de uma conta de administrador real.

**O que o CI do Windows achou e o Linux não** (todos corrigidos, com teste ou etapa de CI que os guarda):

1. Mensagem grande no canal do deep link: o servidor descarta e fecha o pipe com dados não lidos, e no Windows o `Write`
   síncrono do cliente lança `IOException` (no Linux o buffer do socket absorve). O produto já se comportava certo; o teste é
   que presumia o contrário.
2. Ao importar um ponto fora da curva P-256 o CNG lança `PlatformNotSupportedException` e o OpenSSL lança
   `CryptographicException`. O código só tratava a segunda, então no Windows um Hello com MAC1 válido e chave efêmera inválida
   escaparia como exceção. Corrigido com teste determinístico (`Off_curve_ephemeral_key_is_rejected_without_throwing_on_any_platform`).
3. **Pipe do Windows não tem buffer de entrada:** uma escrita só termina quando o outro lado lê. Um teste do pipe com ACL ficava
   parado para sempre (o CI segurou mais de 14 minutos). O teste agora lê antes de escrever e tem prazo, e o passo de testes do CI
   usa `--blame-hang-timeout 5m`, que diz qual teste travou em vez de segurar a execução por horas.
4. **`NETSDK1236`:** na publicação em arquivo único, o SDK deixou a `wintun.dll` (um binário nativo real) **fora** da pasta do serviço
   (a publicação que eu reproduzi no Linux, com um arquivo de teste no lugar da DLL, deixou os arquivos no lugar; não isolei se o gatilho foi a DLL nativa de verdade ou o SDK do Windows). A instalação recusou o serviço com
   "wintun.dll não foi encontrada". Agora a cópia é um alvo explícito do projeto e o CI lista `artifacts/publish/rede` e falha se
   `wintun\wintun.dll` faltar.
5. Uma condição de corrida real, achada rodando os testes do controlador várias vezes (1 a 2 falhas em 45 execuções): sair da rede
   enquanto o anfitrião revoga podia usar a chave de uma sessão já descartada e lançar `ObjectDisposedException`. A sessão agora
   recusa em silêncio depois de descartada (`A_disposed_session_sends_and_opens_nothing_and_never_throws`); 0 falhas em 25 execuções
   seguintes.

6. **Relato de um PC real** (11/12/2026, depois da 1.8.1): a tela mostrou "O serviço está rodando, mas o ScreenFlow não conseguiu falar
   com ele", e o CI nunca tinha visto isso porque todo o autoteste do serviço rodava elevado, e o app de verdade não. **Reproduzido no
   CI com um cliente sem administrador:** a conferência de que o outro lado do pipe é o serviço (abrir o processo do serviço com
   `OpenProcess` e comparar o caminho do executável) é **negada** a esse cliente (erro 5, acesso negado) e passa quando elevado. Com a
   conferência antiga, o app sem administrador nunca falava com o serviço, mesmo ele estando no ar e a conta autorizada. A conferência
   agora compara o PID do outro lado do pipe com o PID que o Windows (SCM) informa para o serviço, que qualquer conta pode perguntar;
   o mesmo cliente sem administrador passa a falar com o serviço (`ping=OK, estado=OK`). Também: a tela e o registro dizem o motivo
   (conta fora da lista, quem responde não é o serviço, conexão fechada, tempo esgotado), e o serviço responde "conta não autorizada"
   em vez de só fechar o pipe e registra o SID recusado. **Limite:** o cliente do CI é um token restrito emulado, não o PC do usuário
   (sem UAC, sem token filtrado de uma conta de administrador real); que essa foi a causa **naquele** PC é a explicação que bate com o
   sintoma e com a reprodução, não algo confirmado no próprio PC. "Reativar o serviço" não corrigiria este caso.

### O que **não** foi testado

- **Conta de administrador com UAC** (token filtrado, mesma conta que aprova o UAC) e **conta comum de verdade**: o app sem administrador
  do CI é um token restrito emulado, não uma sessão real.
- Qualquer NAT, CGNAT, PCP/NAT-PMP/UPnP ou firewall **reais** (o único relato de PC real até agora: CGNAT da operadora com certeza
  alta, NAT que mantém a mesma porta com certeza média e IPv6 global presente, **sem** prova de que o IPv6 é alcançável de fora).
  O P2P (ICE/STUN/TURN) só foi exercitado com o **simulador de NAT** e em loopback; o relay TURN pela internet e um servidor de
  sinalização numa VPS real não foram testados. O container onde isto foi escrito e o runner do CI não têm como reproduzi-los.
- **Dois PCs em redes diferentes**, IPv6 real, o modem Claro + ZTE ZXHN F6600P real. O túnel só foi exercitado em loopback e o
  adaptador/serviço num único PC.
- **Entrar como convidado** passando pelo serviço e pelo adaptador (o autoteste do serviço só exercitou o lado do anfitrião; o convidado só foi
  exercitado nos testes em loopback, com o adaptador simulado).
- Tráfego do ScreenFlow (transmissão, sala, arquivos) **pelo adaptador virtual de verdade**: o autoteste manda pacotes de teste ao
  Wintun, mas não abre uma transmissão sobre a rede privada.
- A tela com um serviço real por trás, o clique no UAC, o instalador e o desinstalador de verdade e um link `screenflow://` abrindo
  o app pelo navegador.
- Desempenho entre dois PCs: o `screenflow-netbench` existe, mas só rodou no mesmo PC (≈0,5 ms, ≈160 Mbit/s em loopback, o que
  **não** diz nada sobre a internet). Não há comparação com Radmin/Tailscale nem medição de CPU. O MTU 1300 foi escolhido por conta, sem
  sonda de MTU do caminho.
- Revisão criptográfica externa e revisão de segurança independente do serviço.
- Binários sem assinatura digital: o SmartScreen avisa.

## O que falta

1. **Teste entre dois PCs reais** em redes diferentes, incluindo o caso do autor (Claro Fibra + ZTE F6600P, CGNAT no IPv4, IPv6
   global): direto por IPv6, relay pelo IPv4, e o `screenflow-netbench` entre eles.
2. Um servidor de sinalização/TURN no ar numa VPS real (o projeto não tem servidor público; ver
   [REDE-PRIVADA-SERVIDOR.md](REDE-PRIVADA-SERVIDOR.md)).
3. TURN por TCP/TLS na porta 443, para redes que bloqueiam UDP (hoje o TURN é só UDP).
4. Testes com PCP, NAT-PMP e UPnP em roteadores reais.
5. Sonda de MTU do caminho (o relay acrescenta cabeçalho; MTU 1300 foi escolhido por conta).
6. Reabrir a rede do anfitrião sozinho depois de reiniciar o PC (hoje é uma ação da pessoa, de propósito) e descoberta de sala
   **através** do túnel.
7. Assinatura digital dos binários e **revisão criptográfica externa** do `SF-NET-v1` e do protocolo de sinalização.
