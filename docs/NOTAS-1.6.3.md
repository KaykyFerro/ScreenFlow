# ScreenFlow 1.6.3

Player embutido no chat, controle remoto de volta no player e foto do servidor no cabeçalho dos canais.

## Player embutido para links no chat
- Links do YouTube (watch, youtu.be, Shorts), Instagram (post, reel), TikTok (link completo do vídeo), Vimeo, Dailymotion, Streamable e arquivos do Google (Drive, Documentos, Planilhas, Apresentações) ganham um cartão **Assistir aqui** logo abaixo da mensagem. O link continua visível e abre no navegador padrão, como antes.
- O player abre numa janela do ScreenFlow (Microsoft Edge WebView2, que já vem no Windows 11 e na maioria dos Windows 10). Nada é carregado até você clicar: ninguém contata o site só por ver a mensagem.
- Segurança: o endereço do player é montado pelo ScreenFlow a partir do identificador do link, só para os sites da lista; a janela só navega nos sites daquele player, nega câmera/microfone/localização e downloads, e abre qualquer outro link no navegador padrão.
- Links curtos (como vm.tiktok.com) e sites fora da lista continuam só como link. Conteúdo que o dono não permite incorporar mostra o aviso do próprio site; use "Abrir no navegador".
- Sem o WebView2 instalado, a janela avisa e oferece abrir no navegador.
- Não testado em PC real: a reprodução de cada site (Instagram e TikTok mudam seus players sem aviso).

## Controle remoto (correções)
- Quem assiste voltou a poder pedir e controlar: o botão de controle remoto, que tinha sumido do player na 1.6.0, está de volta na barra do player (saída por Ctrl+Alt+Home).
- Mouse e teclado capturados numa thread própria; Pause não vira mais Ctrl; controle de jogo é solto ao desligar; envios em ordem; pedido recusado pelo cargo agora responde em vez de sumir.
- No host: aviso "X pediu para controlar o seu PC" com **Ver pedido**.
- Detalhes e passos para testar em dois PCs: `docs/CONTROLE-REMOTO.md`. Não testado em dois PCs reais.

## Servidores
- A foto do servidor aparece também no cabeçalho do painel de canais (antes só na barra de servidores).
