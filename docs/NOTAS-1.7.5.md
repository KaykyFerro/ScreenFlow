# ScreenFlow 1.7.5

## O que mudou
- **Controle de jogo sempre ligado** para quem assiste: não precisa pedir (mouse e teclado continuam só com o "sim" de quem transmite). O controle virtual do host só aparece quando a pessoa mexe no controle dela.
- **Uma seta por pessoa no controle remoto**: em vez de usar o mouse de quem transmite, cada pessoa que controla ganha uma seta de cor sorteada, com o nome dela, por cima da tela. Várias ao mesmo tempo. Detalhes e regras do clique em [CONTROLE-REMOTO.md](CONTROLE-REMOTO.md).
- **Abrir com o Windows já vem ligado na instalação** (caixa marcada no instalador; abre só na bandeja; dá para desligar no Perfil). Atualização silenciosa feita pelo app não religa quem desligou.
- **Webcam do host no player**: quem assiste arrasta o quadrinho para qualquer lugar, puxa o canto de baixo (ou usa a rodinha do mouse) para mudar o tamanho, e clica duas vezes para ir ao próximo canto. Posição e tamanho ficam guardados (frações do player: valem em qualquer tamanho de janela e nunca saem da tela).

## Revisão de segurança (controle remoto)
- A tecla de pânico (Ctrl+Alt+F12) e **Cortar tudo agora** cortam também o controle de jogo que vale sem pedir; ele só volta com **Religar o controle de jogo de quem assiste**. O botão **Cortar** de uma pessoa tira até o controle de jogo dela.
- Sem o "sim" de quem transmite, o botão Xbox do controle não passa (abriria a Game Bar ou o Steam Big Picture, que viram mouse e abrem programas).
- No máximo 4 controles virtuais juntos e um novo por segundo.
- Cortar alguém que segurava dois botões do mouse soltava só o primeiro: agora solta todos. Quem segura um botão e some por 10 s perde a vez para o próximo clique.
- O nome de quem assiste é limpo (sem caracteres invisíveis ou de controle) antes de aparecer na seta.

## Otimização (só o que foi medido)
Revisão do caminho de mídia que a 1.7.4 já tinha mexido, em Linux, sintético (frame de 120 KB, FEC de 10):

| | medido |
|---|---|
| Empacotar + FEC | 24 µs por frame (~0,4 % de um núcleo a 165 FPS), 39 KB alocados por frame |
| Cifrar (AES-GCM) | ~0,8 µs por pacote (~1,4 GB/s) |

Nenhum dos dois pesa o bastante para valer mudar código (o ganho seria menor que a margem de erro e traria risco). Ficaram como estão.

O que a própria 1.7.5 podia piorar foi tratado: o controle de jogo ligado enquanto se assiste acordava 125 vezes por segundo; agora, sem controle plugado (ou com o player atrás de outra janela), acorda 4 vezes por segundo, e a procura por controles nas 4 portas do XInput (lenta quando vazias) é feita a cada 1 s, não a cada 8 ms.

Captura, encoder, GPU e rede real continuam sem medição (precisam de um Windows com placa de vídeo).

## Falta testar em PCs reais
- Duas pessoas controlando ao mesmo tempo: setas, cores, nomes e clique no lugar certo (monitor principal e segundo monitor, DPI diferente).
- Controle de jogo de quem assiste funcionando sem pedir (precisa do driver ViGEmBus no host); Ctrl+Alt+F12 cortando o controle de jogo e o botão Religar devolvendo; o botão Xbox de quem assiste não abrindo a Game Bar no host.
- Instalador: caixa "Abrir o ScreenFlow junto com o Windows" marcada e o app abrindo na bandeja depois de reiniciar.
- Webcam: arrastar e redimensionar com o vídeo na GPU (janela sobreposta) e na CPU.

## Risco conhecido: Steam com suporte a controle Xbox
O controle de jogo vale sem pedir, e o Steam com "suporte a controle Xbox" ligado (Big Picture, ou o Steam Input) trata o controle virtual como um controle de verdade: com ele dá para navegar, mexer no mouse e abrir programas. O botão Xbox/Guide fica bloqueado sem o "sim" do host (para não abrir a Game Bar nem o Big Picture), mas os outros botões e analógicos passam. Quem transmite com o Steam aberto nesse modo deve saber disso. Para cortar: o controle de jogo some se o ScreenFlow encerrar a transmissão ou a pessoa sair; a tecla de pânico (Ctrl+Alt+F12) corta o controle de jogo também. O limite é de 4 controles virtuais ao mesmo tempo.
