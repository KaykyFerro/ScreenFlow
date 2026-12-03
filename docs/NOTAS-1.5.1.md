# ScreenFlow 1.5.1

Correção pequena, só da lista de transmissões.

## O que mudou

- **Quem transmite pelo Tailscale agora aparece em "Assistir".** O Tailscale não repassa broadcast, então o anúncio da
  transmissão só chegava se a sala já tivesse achado quem assiste. Agora:
  - quem transmite manda o anúncio direto para todos os PCs com Windows online na rede do Tailscale (pela lista do
    próprio Tailscale), além de quem já está na sala;
  - quem assiste também monta a lista pela presença da sala (que já carrega endereço, porta, PIN e modo de quem está ao
    vivo), então a transmissão aparece mesmo se o anúncio se perder. Vale para todos os servidores da sala.
- **Selo da rede em cada cartão**: Tailscale, Radmin VPN ou rede local, ao lado do modo (tela, câmera, festa). Pelo
  servidor ScreenFlow o cartão continua dizendo "pelo servidor …".
- "Assistir" conecta direto com um clique, sem digitar o IP.

## O que foi conferido

- Teste automatizado da conversão presença → anúncio (endereço, porta, PIN, câmera, espectadores).
- Build e testes do CI do Windows.

## Ainda precisa de PCs reais

Transmitir de um PC pelo Tailscale e ver o cartão com o selo "Tailscale" em outro PC; o mesmo com o Radmin VPN.
