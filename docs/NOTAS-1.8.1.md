# ScreenFlow 1.8.1: rede privada (experimental)

Primeira versão da **rede privada nativa** (ScreenFlow Network): uma rede virtual só de vocês, por convite, sem Radmin, Tailscale
nem outra VPN. É **experimental**: o CI do Windows prova o adaptador e o serviço num PC, mas **nunca rodou entre dois PCs reais**,
e não há hole punching nem relay (quem está atrás de CGNAT ou NAT simétrico não conecta). O Radmin e o Tailscale continuam
funcionando como antes. O estado detalhado, o que foi provado e o que falta está em [REDE-PRIVADA.md](REDE-PRIVADA.md).

## O que há de novo

- **Configurações › Rede privada**: uma rede virtual só de vocês, entrada por convite
  (`screenflow://network/join/<token>`), sem Radmin, Tailscale, ZeroTier nem Hamachi.
  - Um PC é o **anfitrião**: cria a rede, gera convites (validade de 1 hora a 7 dias, 1 a 20 usos, com ou sem aprovação),
    aprova ou recusa cada pessoa, revoga, pausa e encerra.
  - Os outros **entram colando o link** (ou abrindo-o: o instalador registra `screenflow://`). Entrar é sempre um clique da
    pessoa; o link só preenche a tela.
  - Só o prefixo virtual (`10.x.y.0/24`) passa pelo túnel. A rota padrão **não muda**, a rede de casa do anfitrião **não aparece** para
    os convidados e convidado não fala com convidado, a menos que o anfitrião libere.
  - A tela mostra o **caminho real** ("IPv4 direto" ou "IPv6 direto", só depois de um pacote autenticado chegar por ele; antes
    disso, "sem caminho confirmado"), latência, tráfego, impressão digital do anfitrião e de cada membro.
- **Diagnóstico da conexão** (não precisa de administrador nem do serviço): mede o NAT (STUN), lê o endereço WAN do modem por
  UPnP **sem abrir porta**, diz se há CGNAT, NAT duplo, IPv6 ou firewall com **grau de certeza**, nunca diz que abrir porta resolve
  CGNAT, e exporta um relatório com os endereços mascarados.
- **Passo a passo do modem**, com um guia genérico e um para **Claro Fibra + ZTE ZXHN F6600P**, ilustrações originais (não são
  capturas do seu modem), valores reais deste PC prontos para copiar e "Testar novamente". Nunca manda usar DMZ, desligar o
  firewall nem digitar a senha do modem, e o ScreenFlow nunca pede essa senha.
- **Endereço público informado por você**: quem já encaminhou a porta no modem pode digitar o IPv4 público ao criar a rede (ou usar o
  que o teste da conexão viu, se for público de verdade). Ele entra no convite como mais um caminho a tentar; o ScreenFlow não
  confirma que a porta está aberta. Endereço de rede interna e de CGNAT é recusado.
- **UPnP é uma escolha**: só pede ao roteador para abrir a porta UDP do ScreenFlow se a pessoa marcar, confere o mapeamento e remove
  ao encerrar a rede.
- **Instalador**: registra `screenflow://` para a sua conta e tem uma opção (desmarcada) que só abre a tela da rede privada. **O
  instalador não instala o serviço**: quem faz isso é o botão "Ativar a rede privada" dentro do app, com o pedido de permissão do
  Windows.
- **Serviço do Windows** (`ScreenFlow Network`, em `%ProgramFiles%\ScreenFlow Network`) com o adaptador Wintun 0.14.1. A
  desinstalação do ScreenFlow pede permissão para removê-lo.

## O que mudou em código que já existia

- `TunnelSession`: apagar a sessão passa a esperar o envio/abertura em andamento e depois só devolve "nada". Uma corrida real
  (sair da rede enquanto o anfitrião revogava) lançava `ObjectDisposedException`.
- O app descarta **todos** os outros argumentos quando é aberto por um link `screenflow://` (antes de decidir se roda como
  diagnóstico, autoteste ou instalação do serviço): aspas dentro do endereço não viram opções.
- Publicação do serviço em arquivo único: a `wintun.dll` agora é copiada por um alvo explícito do projeto, porque o SDK a deixava
  de fora (aviso `NETSDK1236`) e a instalação recusava o serviço. O CI confere o conteúdo da pasta `rede` antes do autoteste.
- CI: o passo de testes ganhou `--blame-hang-timeout 5m` e limite de 25 min.
- `StartupOptions`: `--rede-privada` (só abre a tela).

## Limites e riscos conhecidos

Estão detalhados em [REDE-PRIVADA.md](REDE-PRIVADA.md). Os principais:

1. **Não há hole punching nem relay.** Quem está atrás de CGNAT ou de NAT simétrico não conecta; o diagnóstico mostra isso.
2. **Nada foi testado com dois PCs reais em redes diferentes**, nem com um modem real (nem o ZTE F6600P), UPnP real ou IPv6 real.
3. A composição do handshake `SF-NET-v1` **precisa de revisão criptográfica externa**.
4. Binários sem assinatura digital; a instalação elevada copia de uma pasta do app que o usuário consegue alterar.
5. Depois de reiniciar o PC, a rede do anfitrião não reabre sozinha. Uma rede por vez.
6. O ScreenFlow trata a rede privada como "rede local" (10.x): não há um tipo próprio nas preferências de rede; quem entra usa o
   endereço do anfitrião que a tela mostra.
