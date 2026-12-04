# ScreenFlow 1.7.0

Novo layout no estilo da prévia "ScreenFlow Layout Social": janela única com servidores e canais sempre à esquerda, chamada no centro, amigos, status e um chat mais completo.

## Janela única
- A barra de servidores, os canais e as pessoas ficam sempre na janela. Visão geral, Transmissão, Assistir, Monitoramento, Configurações e Atualizações abrem no centro, no lugar da conversa. O menu da esquerda fica recolhido, a menos que você o abra.
- Clicar num canal de texto, num servidor ou numa conversa traz a conversa de volta para o centro.

## Início e amigos (nova tela inicial)
- Abas Disponível, Todos, Pendente, Transmissões (com o selo RADMIN, TAILSCALE ou REDE LOCAL) e Adicionar amigo, e ao lado **Ativo agora** (amigos transmitindo ou na voz, com atalho para assistir).
- O pedido de amizade vai cifrado pela rede, pelo mesmo canal das mensagens diretas. Só dá para pedir a quem está online numa das suas salas ou servidores. Pedido com nome parecido com o de alguém que você conhece mostra aviso e pede para conferir o código de segurança. Detalhes em `docs/AMIGOS.md`.

## Chamada
- Entrar num canal de voz abre a chamada no centro: grade com as transmissões que você assiste e um quadro para cada pessoa na voz (borda verde quando fala). Clique num quadro para pôr em foco.
- Barra com microfone, câmera, tela, festa de música, controle remoto, mixer e sair, e o chat do canal ao lado da chamada.
- Canal chamado **Palco**: num servidor com dono, só o dono e quem tem cargo que pode expulsar falam; os outros entram mudos e ouvem. A regra vale no ScreenFlow 1.7.0 de quem ouve (versões antigas ouvem todo mundo).
- Tempo conectado no canal ao lado do nome.

## Status, atividade e atalhos
- Status Disponível, Ausente (sozinho depois de 10 minutos sem uso, fora da voz), Não perturbar (sem sons nem avisos) e Invisível (aparece desconectado para quem tem a 1.7.0; versões antigas ainda veem online).
- Atividade: mostra o nome do jogo ou programa **em tela cheia** (nunca o título da janela). Pode desligar em "Atividade, atalhos e avisos".
- Atalhos globais (desligados até você ligar): microfone, som, Não perturbar e iniciar/parar a transmissão.
- Clique no seu cartão (canto do menu) para escolher o status; clique em alguém da voz para ver o cartão de perfil.

## Chat
- Reações com emoji (assinadas por quem reagiu), mensagens fixadas (só neste PC), busca nas mensagens do servidor, ver as respostas de uma mensagem, menções com @ (destaque quando chamam você) e botão de GIF.
- Cada tipo de aviso (mensagem direta, mensagem de canal, alguém ao vivo) pode ser desligado.

## Correções da revisão final
- Clicar num canal, servidor ou conversa com outra tela no centro não mostrava a conversa.
- Com a chamada aberta por cima de uma tela, clicar no item dela no menu não fazia nada.
- Quadro de voz que parava de mostrar quem fala depois de trocar de servidor; botão Assistir do quadro de alguém de outro servidor.
- Os botões da chamada desligavam a opção "Mandar a câmera junto" da tela de transmissão.
- Controle remoto: uma tecla segurada podia ficar presa no PC do host ao passar o foco para o chat da chamada.
- Clicar num nome da lista de menções (@) não escolhia o nome.

## Status personalizado, emojis, avisos por canal e servidores públicos
- **Status personalizado**: clique no seu cartão (canto do menu) › "Definir um status personalizado…". Texto de até 40 letras, com emoji, que aparece ao lado do seu nome na lista de pessoas e no cartão de perfil. Vai no pacote de presença (campo novo, versões antigas ignoram) e some com o status Invisível. O texto é limpo (sem quebras de linha, caracteres de controle nem marcas invisíveis).
- **Emojis do servidor**: aba **Emojis** em "Cargos e servidor". O dono, ou quem tem o novo poder **Gerenciar emojis**, manda imagens (viram PNG de até 96 KB, 96×96) com um nome (`:nome:`, letras minúsculas, números e `_`). São até 50 por servidor. Cada emoji é um registro assinado, como os cargos e a foto do servidor (tipo novo `Emoji`): todo PC confere a assinatura e a permissão, e o resultado é igual em todos. No chat, escreva `:nome:` ou use o botão de emojis ao lado do GIF; o texto vira a imagem. Nas reações, o menu de reagir mostra os emojis do servidor depois dos comuns. Quem ainda está numa versão antiga vê o `:nome:` e não vê as reações novas.
- **Avisos por canal**: botão direito no canal › "Avisos deste canal": todas as mensagens, só menções (@seu nome ou @todos) ou silenciado (sem bolinha, som nem aviso; a conversa continua chegando). É uma escolha só deste PC, guardada nas configurações.
- **Servidores públicos na rede**: botão "+" da barra de servidores › "Descobrir servidores na rede…". O **dono** liga "Servidor público" em "Cargos e servidor" (desligado por padrão, com confirmação). O PC do dono anuncia o servidor (nome, quantas pessoas, assinado com a chave dele) a cada 5 segundos no Radmin, no Tailscale (para os PCs que ele já viu) e na rede local. Quem quer entrar pede ao dono; o ScreenFlow dele responde sozinho com o convite cifrado só para quem pediu. Funciona só com o ScreenFlow do dono aberto. A chave do servidor nunca vai no anúncio.

### Protocolo novo (para a revisão de segurança)
Três pacotes abertos na porta da sala (UDP 47802), tipos 21 a 23, tratados pela `RoomHub` antes de qualquer sala (`PublicServers.cs`):
- **Anúncio (21)**: assinado (ECDSA P-256) com a chave do dono, que vai no próprio anúncio; a assinatura cobre o id do dono, a etiqueta do servidor, o nome, o número de pessoas e a hora. Quem recebe confere o formato, o tamanho, o nome limpo e a hora (até 2 minutos de diferença, contra repetição antiga) antes de guardar.
- **Pedido (22)**: a etiqueta do servidor e uma chave ECDH descartável de quem pede. Sem assinatura (qualquer um pode pedir).
- **Resposta (23)**: o convite (`SF3-…`) cifrado com AES-GCM; a chave nasce de uma chave descartável nova do dono com a de quem pediu (ECDH + HKDF), e a resposta toda é assinada pelo dono. Quem pediu só abre se a assinatura bate com a chave do anúncio, se é para o id e para a chave descartável dele, se a hora é recente, e se o convite é do servidor (mesma etiqueta) e do dono que o anúncio disse.
- **Limites de abuso**: no máximo 8 anúncios por origem e 300 no total a cada 10 s; 64 servidores na lista, 4 por origem, esquecidos em 20 s sem anúncio; o dono atende no máximo 2 pedidos por minuto por origem e 20 no total, e não responde a quem foi expulso ou banido; no máximo 4 pedidos nossos esperando.
- Quem estiver na mesma rede e entrar em um servidor público passa a ter a chave dele: o dono pode expulsar ou banir (cargos), mas não "tirar" a chave. Por isso a opção vem desligada e pede confirmação.

## Ainda não existe (da prévia)
Pedido para falar no Palco, efeitos e fundo da câmera e cancelamento de ruído (outra frente da 1.7.0). Na prévia, "Adicionar amigo" era por nome; no app é pela lista de quem está nas suas salas.

## Não testado em PCs reais
Servidor público entre dois PCs (anúncio, pedido e entrada), emojis de servidor entre dois PCs (envio e download da imagem, reações) e avisos por canal com mensagens de verdade. Grade e Palco entre dois PCs, pedidos de amizade entre dois PCs, status Invisível, atividade com um jogo em tela cheia, atalhos globais com outros programas abertos e o visual no Windows fora das capturas do CI.
