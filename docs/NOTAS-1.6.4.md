# ScreenFlow 1.6.4

Mini player dentro do chat e correção do erro 153 do YouTube.

- O cartão **Assistir aqui** agora abre o player **dentro da própria mensagem**, sem outra janela. Um player por vez: ao abrir outro, o anterior volta a ser cartão. **Fechar** para o vídeo e o som; **Abrir em janela** passa para uma janela maior (tela cheia dos sites funciona melhor lá).
- Erro 153 do YouTube ("Erro de configuração do player"): o player não é mais aberto direto. Ele vai num iframe de uma página local mínima servida por um nome de site virtual em https (`screenflow-player.example`), que dá ao YouTube a origem que ele exige. A página só carrega o iframe dos sites daquele player (CSP) e não tem scripts.
- Ao rolar o chat, o player some enquanto não está inteiro à vista (o som continua) e volta ao rolar de volta; isso evita o player desenhar por cima do cabeçalho ou da caixa de mensagem (limite do WebView2).
- Mantém a 1.6.3: só abre depois do clique, só sites da lista, câmera/microfone/localização/downloads negados, novas janelas vão ao navegador padrão.
- Não testado em PC real: YouTube sem erro 153 e a reprodução de Instagram, TikTok, Vimeo e Drive dentro do chat.
