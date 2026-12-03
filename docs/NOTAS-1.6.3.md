# ScreenFlow 1.6.3

Player embutido para links no chat.

- Links do YouTube (watch, youtu.be, Shorts), Instagram (post, reel), TikTok (link completo do vídeo), Vimeo, Dailymotion, Streamable e arquivos do Google (Drive, Documentos, Planilhas, Apresentações) ganham um cartão **Assistir aqui** logo abaixo da mensagem. O link continua visível e abre no navegador padrão, como antes.
- O player abre numa janela do ScreenFlow (Microsoft Edge WebView2, que já vem no Windows 11 e na maioria dos Windows 10). Nada é carregado até você clicar: ninguém contata o site só por ver a mensagem.
- Segurança: o endereço do player é montado pelo ScreenFlow a partir do identificador do link, só para os sites da lista; a janela só navega nos sites daquele player, nega câmera/microfone/localização e downloads, e abre qualquer outro link no navegador padrão.
- Links curtos (como vm.tiktok.com) e sites fora da lista continuam só como link. Conteúdos que o dono não permite incorporar mostram o aviso do próprio site; use "Abrir no navegador".
- Sem o WebView2 instalado, a janela avisa e oferece abrir no navegador.
- Não testado em PC real: reprodução de cada site (Instagram e TikTok mudam seus players sem aviso).
