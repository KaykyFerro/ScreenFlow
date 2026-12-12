# Servidor P2P da rede privada (sinalização + STUN/TURN)

O P2P da rede privada precisa de um servidor **seu**. O ScreenFlow não traz servidor público embutido, de propósito: ninguém
inventa endereço nem credencial por você. Sem servidor configurado, a rede continua funcionando como antes (endereços do
convite, LAN, Radmin/Tailscale); só o P2P com travessia de NAT e o relay ficam desligados.

O servidor tem três peças, todas em `deploy/rendezvous/`:

| Peça | O que faz | Porta |
|---|---|---|
| `rendezvous` (`src/ScreenFlow.Rendezvous`) | Sinalização WebSocket: apresenta host e convidado, repassa os sinais ICE assinados, entrega credenciais TURN temporárias | 8080 interna (sem porta publicada) |
| `caddy` | TLS automático (Let's Encrypt) na frente do rendezvous; só `/v1` e `/health` passam | 80/tcp, 443/tcp |
| `coturn` 4.6 | STUN e TURN (RFC 8489/8656) com credenciais de validade curta (`use-auth-secret`) | 3478/udp, 49160–49400/udp |

**O que o servidor nunca vê:** mídia, pacotes do túnel ou chaves. O sinal ICE é assinado de ponta a ponta pelos dois PCs; o
servidor não consegue alterá-lo sem que a assinatura falhe. O relay TURN carrega só pacotes do túnel `SF-NET-v1`, já cifrados
com AES-256-GCM pelas chaves que só os dois PCs têm.

## 1. Máquina

Testado com Docker no container de desenvolvimento (ver "O que foi validado"). O alvo é **Ubuntu 24.04 LTS** numa VPS com IPv4
público (e IPv6, se houver). Estimativa, **não medida**: 1 vCPU e 1 GB devem bastar para a sinalização; o que pesa é a banda do
TURN (cada relay ativo vai até `TURN_MAX_BPS`, padrão 50 Mbit/s).

```bash
sudo apt-get update && sudo apt-get install -y docker.io docker-compose-v2 ufw
```

```bash
sudo systemctl enable --now docker
```

## 2. DNS

Crie um registro `A` (e `AAAA`, se a VPS tiver IPv6) apontando o domínio da sinalização (ex.: `sinal.seudominio.com.br`) para a
VPS. O Caddy só obtém o certificado depois que o DNS resolver.

## 3. Firewall

Libere só o necessário. Não abra a porta 8080.

```bash
sudo ufw allow OpenSSH
```

```bash
sudo ufw allow 80/tcp && sudo ufw allow 443/tcp
```

```bash
sudo ufw allow 3478/udp && sudo ufw allow 49160:49400/udp
```

```bash
sudo ufw enable
```

Se o provedor tiver firewall próprio (grupo de segurança), libere as mesmas portas lá.

## 4. Segredo do TURN

O rendezvous e o coturn compartilham um segredo para gerar e conferir as credenciais temporárias. Ele **nunca** vai para o
`.env`, para o git ou para os convites.

```bash
cd deploy/rendezvous && mkdir -p secrets && chmod 700 secrets
```

```bash
openssl rand -base64 48 > secrets/turn_secret && chmod 644 secrets/turn_secret
```

Por que 644 dentro de uma pasta 700: os dois contêineres rodam como usuário não-root e precisam ler o arquivo montado; a pasta
700 impede que outros usuários da VPS cheguem até ele. Se o arquivo não puder ser lido ou tiver menos de 32 caracteres, **os
dois serviços recusam subir** com uma mensagem clara (falha fechada): não existe modo "TURN sem senha".

`secrets/` e `.env` estão no `.gitignore`.

## 5. Configuração (`.env`)

```bash
cp .env.example .env
```

| Variável | Uso |
|---|---|
| `RV_DOMAIN` | Domínio da sinalização. O convite vai levar `wss://<RV_DOMAIN>/v1` |
| `TURN_PUBLIC_HOST` | Nome ou IP pelo qual os PCs chamam o TURN (pode ser o mesmo domínio) |
| `TURN_REALM` | Realm do coturn (normalmente o domínio). Obrigatório |
| `TURN_REGION` | Nome curto da região mostrado no diagnóstico (ex.: `sa-east`) |
| `TURN_EXTERNAL_IP` | Só se a VPS tiver IP privado na interface (atrás de NAT do provedor): `IP_PUBLICO/IP_PRIVADO` |
| `TURN_MAX_BPS` | Teto de banda por relay, em **bytes**/s (padrão 6250000 = 50 Mbit/s). Abaixo de ~20 Mbit/s uma transmissão em alta qualidade pode ser cortada pelo coturn (estimativa pelos bitrates do app, não medida), e o ScreenFlow lê isso como perda e baixa a qualidade |
| `RV_TURN_TTL_SECONDS` | Validade das credenciais TURN (60–86400; padrão 600) |
| `RV_MAX_CONNECTIONS` | Teto de conexões WebSocket simultâneas |
| `RV_MAX_PER_ADDRESS` | Teto de conexões por IP de origem |

Variáveis que o rendezvous entende (o compose já preenche as que dependem do `.env`):

| Variável | Uso |
|---|---|
| `RV_STUN_URLS` | Lista de `stun:host:porta` entregue aos PCs |
| `RV_TURN_URLS` | Lista de `turn:host:porta#região` (só UDP). Várias regiões = vários itens; o PC aloca em todas em paralelo e mantém as que responderem até 750 ms depois da primeira |
| `RV_TURN_SECRET_FILE` / `RV_TURN_SECRET` | Segredo compartilhado com o coturn (prefira o arquivo) |
| `RV_TRUSTED_PROXIES` | IPs de proxy cujo `X-Forwarded-For` é aceito (no compose, o Caddy) |
| `RV_METRICS_ALLOW` | IPs que podem ler `/metrics` além do loopback |

## 6. Subir

```bash
docker compose up -d --build
```

```bash
docker compose ps
```

O rendezvous tem `HEALTHCHECK` próprio (`--health`); o Caddy só sobe depois que ele estiver saudável. Confira de fora:

```bash
curl -fsS https://sinal.seudominio.com.br/health
```

Deve responder `ok`. `https://…/v1` sem WebSocket responde 426 e qualquer outro caminho, 404.

## 7. Usar no ScreenFlow

Na tela **Rede privada → Criar rede**, preencha "Servidor de sinalização para P2P (opcional)" com `wss://sinal.seudominio.com.br/v1`. Os convites
passam a ser `SFN2` (levam esse endereço). Para desligar o P2P numa rede, escreva `nenhum`.

Para medir de verdade entre dois PCs, use o `screenflow-netbench` (ver `docs/REDE-PRIVADA.md`, "Medição").

## 8. Mais regiões

Suba outro coturn (outra VPS) com **o mesmo segredo** e acrescente em `RV_TURN_URLS`, por exemplo
`turn:sinal.seudominio.com.br:3478#sa-east,turn:us.seudominio.com.br:3478#us-east`. Se uma região estiver fora do ar, o PC
não espera por ela: depois que a primeira alocação dá certo, as outras têm 750 ms e são abandonadas.

## 9. Monitoramento

- `/health`: liveness (o Docker usa).
- `/metrics` (formato Prometheus): conexões, hosts, convidados, sinais repassados e conexões recusadas. Só responde para o
  loopback ou IPs em `RV_METRICS_ALLOW`; de fora dá 404.
- Logs: `docker compose logs -f rendezvous coturn caddy`. O coturn loga no stdout sem `software-attribute`.

## 10. Atualizar

```bash
git pull && docker compose up -d --build
```

Os PCs reconectam sozinhos à sinalização; túneis já estabelecidos não dependem dela.

## Endurecimento que já vem no compose

- Rendezvous: sistema de arquivos só leitura, `cap_drop: ALL`, `no-new-privileges`, usuário não-root, sem porta publicada.
- Coturn: só UDP (`no-tcp-relay`, sem TLS/DTLS, sem CLI), cotas por usuário e total, `max-bps` (`TURN_MAX_BPS`), e **`denied-peer-ip`** para todas
  as faixas privadas, CGNAT, loopback, link-local, multicast, NAT64 e ULA: o relay não serve para alcançar a rede da VPS nem a
  de ninguém.
- Caddy: HSTS e só `/v1` e `/health` expostos.

## Riscos que você assume ao operar o servidor

- **Quem souber a sala de um host consegue credencial TURN enquanto o host estiver online.** A sala é derivada da chave pública
  do host e está em todo convite dele, inclusive nos revogados. Com a credencial a pessoa não entra na rede (o túnel exige o
  convite e o handshake `SF-NET-v1`), mas consegue usar banda do seu TURN. Mitigações: validade curta (`RV_TURN_TTL_SECONDS`),
  cotas, `TURN_MAX_BPS` e `denied-peer-ip`. Se isso virar problema, troque o segredo (todas as credenciais caem) ou recrie a rede
  (chave nova = sala nova).
- `TURN_MAX_BPS` vale por sessão: com muitas pessoas no relay, a banda da VPS acaba antes. Acompanhe o consumo.
- O servidor vê metadados: IPs dos PCs, horários e que salas existem.
- TURN só por UDP: redes que bloqueiam UDP (algumas corporativas) não conseguem relay. TURN por TCP/TLS 443 **não** está
  implementado.

## O que foi validado (e o que não foi)

Validado no container de desenvolvimento (Linux, Docker 29.9): imagem construída, rendezvous saudável como usuário não-root,
`/health`, `/v1` (426), `/metrics` de fora (404), recusa com segredo ilegível, `caddy validate`, pilha completa com TLS interno
do Caddy, `screenflow-netbench` através de `wss://localhost/v1` (40/40 sondas), e alocação TURN real no coturn 4.6 com o
cliente do ScreenFlow (credencial válida aceita; senha errada, credencial vencida e peers em 10/8 e 169.254/16 recusados).
Nas duas rodadas ponta a ponta o caminho escolhido foi direto (mesma máquina): **o tráfego pelo relay do coturn real não foi
exercitado**, só a alocação e as permissões.

**Não validado:** uma VPS real com Let's Encrypt, DNS e firewall de provedor; dois PCs em casas diferentes usando o servidor;
relay ponta a ponta através da internet.
