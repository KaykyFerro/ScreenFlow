# ScreenFlow 1.7.6

Correções do teste da 1.7.5.

## O que mudou
- **Quadros da chamada de voz no tamanho de referência**: cada quadro é um retângulo 16:9 do maior tamanho que cabe (como no Discord), centralizado, com 8 px entre eles. Antes cada quadro esticava até preencher a célula (numa janela larga e baixa, duas pessoas viravam duas colunas quase quadradas). A foto encolhe em quadros pequenos para o botão Assistir caber. Uma transmissão sozinha continua ocupando tudo.
- **Tela cheia de verdade**: o vídeo que pediu a tela cheia ocupa a tela inteira, sem os outros quadros da chamada e sem a faixa de 36 px da barra de título que ficava de fora. O player também voltava a criar a janela de vídeo ao mudar de lugar (o que podia deixar o vídeo preto ou parado): agora só cria uma vez. F e Esc voltam a funcionar logo depois de entrar e sair.
- **Estatísticas só depois do clique**: "1080p · 88 FPS · 7,1 Mbps" (a qualidade e a bitrate ao lado do AO VIVO) e o painel de estatísticas só aparecem depois de clicar no botão delas (ou F3). O painel aparecia sozinho toda vez que o player ficava visível.
- **Barra flutuante dentro do quadro**: ela (e as estatísticas e etiquetas) acompanha o quadro mesmo quando ele muda de lugar sem mudar de tamanho (grade reorganizada, chat aberto, coluna arrastada), nunca sai do quadro, encolhe em quadros estreitos e some em quadros pequenos demais.
- **Botão Assistir na chamada**: a pessoa que está em dois servidores aparecia como "não está ao vivo" (valia a primeira linha achada, não a que está ao vivo). Também se atualiza na hora (e a cada segundo) quando alguém começa a transmitir.
- **AO VIVO de quem transmite**: embaixo da foto de quem assiste aparece a perda de pacotes ("2,3% perda") de quem perde 0,5% ou mais ou tem ping acima de 100 ms (aí junto com o ping: "0% perda · 134 ms"). Amarelo; vermelho com perda de 3% ou mais ou ping acima de 250 ms. Quem assiste pelo servidor ScreenFlow não tem medição própria e não aparece.
- **Controle remoto (modo mouse)**:
  - Causa 1: quem transmite abria "Ver a minha tela" e controlava a si mesmo (a tela dentro da tela): o ponteiro dele andava dentro do vídeo da própria tela. Agora a própria tela não oferece controle e o host ignora pedido e entrada dela.
  - Causa 2: se o "soltar" de um clique se perdesse, o ponteiro real do host ficava preso na seta da outra pessoa enquanto ela mexesse o mouse (a vez só era conferida quando outra pessoa clicava). Agora um relógio solta o botão de quem some por 10 s ou segura por mais de 30 s.
  - Ao fim do clique o ponteiro só volta ao lugar de antes se o host não tiver mexido o próprio mouse no meio (antes era puxado de volta).
  - As proteções da revisão de segurança da 1.7.5 continuam (pânico, botão Xbox, limite de controles, nomes limpos).

## Falta testar em PCs reais
- Tela cheia pelo botão (e F, duplo clique, Esc) com a chamada aberta e uma transmissão; trocar de tela cheia várias vezes com o vídeo na GPU.
- Os quadros da chamada em janelas de tamanhos diferentes, com 2 a 6 pessoas e com o quadro em foco.
- A barra flutuante em quadros pequenos e ao arrastar as colunas do chat.
- O botão Assistir para alguém que está em dois servidores.
- A perda e o ping no AO VIVO com alguém de conexão ruim.
- O mouse com duas pessoas: soltar o botão com a rede ruim e o ponteiro do host voltando.
