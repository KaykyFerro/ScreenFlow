# ScreenFlow 1.8.5

Rede privada com P2P nativo. **Nada disto foi testado entre dois PCs reais nem através de um NAT real**: o que existe são
testes automáticos (com um simulador de NAT), o CI do Windows e uma pilha de servidor rodada numa só máquina. Detalhes, limites e
o que falta em [REDE-PRIVADA.md](REDE-PRIVADA.md).

- **P2P (opcional):** ICE (RFC 8445) com STUN no mesmo socket do túnel e TURN (RFC 8656) só como último recurso. Só liga numa rede
  criada com um **servidor de sinalização** — o ScreenFlow não traz servidor público; cada um sobe o seu com o guia
  [REDE-PRIVADA-SERVIDOR.md](REDE-PRIVADA-SERVIDOR.md) (Docker + Caddy + coturn). Sem servidor, a rede funciona como antes.
- **Convites `SFN2`** levam o endereço do servidor; os `SFN1` antigos continuam valendo. Os sinais ICE são assinados de ponta a ponta:
  o servidor não consegue se passar por ninguém, e o relay só vê pacotes já cifrados.
- **Entrada mais rápida:** os endereços do convite e o P2P são tentados ao mesmo tempo; um P2P lento não atrasa quem já tem caminho.
- **Porta no roteador:** PCP e NAT-PMP antes do UPnP. A tela diz se o mapeamento foi só pedido ou confirmado, se o WAN do roteador é
  público ou CGNAT (aí o mapeamento é desfeito) e se alguém de fora já chegou de verdade.
- **Caminho:** direto (verde) ou relay (azul, "não é direto"); nunca relay mostrado como direto. O diagnóstico exportado diz em que
  etapa o P2P falhou.
- **`screenflow-netbench`:** mede RTT, jitter, perda e vazão de um caminho P2P real entre dois PCs.
