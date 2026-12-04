# ScreenFlow 1.7.1

O app igual à prévia aprovada ("ScreenFlow Layout Social"). A 1.7.0 tinha a ideia da prévia, mas a janela ainda era a antiga por fora: o menu grande da esquerda, a voz e o seu cartão dentro dele, e a transmissão abrindo em outra janela. Na 1.7.1 a janela segue a prévia tela por tela.

## Transmissão dentro da chamada
- Assistir alguém abre a tela dentro do quadro dessa pessoa na chamada, não numa janela separada. O quadro mostra AO VIVO, a resolução e os FPS, os Mbps, o nome e quantos assistem.
- Abrir numa janela separada continua existindo: o botão no quadro, ou "Abrir as transmissões numa janela separada" em Configurações › Assistir e player.
- Barra da chamada com o botão de efeitos da câmera (sem efeito, desfocar, imagem) e o sair em vermelho.

## Janela
- O menu antigo da esquerda saiu. Ficam a coluna de servidores (o logo abre o Início, selo RD ou TS da rede, não lidas, + e ⌕ para descobrir servidores) e uma barra de título fina.
- Embaixo dos canais: **Voz conectada** (canal · servidor, sair, tela, câmera, festa de música e controle remoto) e o seu cartão (status, microfone, fone, mixer e configurações). Clicar no cartão escolhe o status.
- O nome do servidor tem o selo da rede (RADMIN, TAILSCALE, REDE LOCAL) e o ▾ com as opções. "Adicionar alguém pelo IP" foi para esse menu.

## Canais e membros
- Categorias recolhíveis (▾ CANAIS DE TEXTO, ▾ CANAIS DE VOZ). Ícones: 📢 nos canais de anúncios, 🎙 no Palco, 🎵 nos de música, 💤 no afk.
- Na voz: AO VIVO ao lado de quem transmite, 🎵 em quem está numa festa de música e o seu tempo no canal.
- Coluna de membros: o cartão **Atividade** em cima (quem está na festa de música, com a onda, ou transmitindo, com o Assistir) e as pessoas agrupadas pelo cargo mais alto: DONO 👑 (em âmbar), cada cargo com a cor dele, MEMBRO e OFFLINE (quem já passou pelo servidor). Clicar abre o cartão de perfil.

## Chat
- Cabeçalho numa linha: # canal | descrição, e os botões de fixadas, tópicos (mensagens com respostas), avisos do canal, membros e a busca.
- Linha com a data quando muda o dia, o cargo ao lado do nome (DONO, ADMIN...) e o nome na cor do cargo.
- Caixa de escrever numa peça só (+, texto, GIF, figurinhas, microfone e enviar), com "Fulano está digitando…" em cima. As dicas de teclado saíram; avisos importantes (versão antiga, gravando) continuam aparecendo.

## Início e conversa privada
- O Início usa a coluna da esquerda: busca, Amigos, Assistir transmissões, Pacotes de figurinhas e MENSAGENS DIRETAS (com o + para começar uma conversa e o que cada pessoa está fazendo).
- Amigos com as abas na barra de cima e o **Ativo agora** com cartões: miniatura com AO VIVO e Assistir, a onda da festa de música e quem está na voz junto.
- Conversa privada com a foto da pessoa e "🔒 cifrada · o que ela está fazendo" no cabeçalho, o aviso de conversa cifrada no começo e o painel da pessoa fechado até você abrir.

## Configurações
- Abrem numa janela por cima de tudo, com a lista da esquerda: Minha conta, Perfil, Voz e áudio, Vídeo e transmissão, Rede (Radmin / Tailscale), Temas, Atualizações, Atalhos, Notificações, Privacidade e status, e em "Mais": Assistir e player, Servidor ScreenFlow, Transmitir, Monitoramento e Visão geral. Esc ou Fechar volta.

## O que ficou diferente da prévia, e por quê
- **Categorias com nome livre** (as "Festa de música" e "Minecraft" da prévia): os canais circulam entre os PCs numa tabela que as versões antigas leem com tamanho exato. Uma categoria nova precisa de um pacote novo na rede, para não quebrar quem está na 1.7.0 ou antes. Fica para uma próxima versão; hoje há as duas categorias de sempre, agora recolhíveis.
- **Latência em ms** na Voz conectada: a voz ainda não mede o tempo de ida e volta. O painel mostra canal · servidor.
- **"Fulano entrou no servidor"** no chat e **amigo por nome#0000**: não existem no app ainda (não há servidor central de nomes; a busca de amigos continua sendo por quem está nas suas salas).
- **Ligar, câmera e tela** no cabeçalho da conversa privada: a conversa privada não tem chamada própria. Os botões não foram colocados para não ficar botão que não faz nada.

## Não testado em PCs reais
- Assistir dentro da chamada e abrir numa janela separada entre dois PCs, a voz e o controle remoto pela Voz conectada, e a janela de configurações por cima de uma chamada com vídeo. O CI do Windows confere a compilação, os testes e as capturas de tela.
