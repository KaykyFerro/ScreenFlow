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

## Palco: pedir para falar
- Quem está ouvindo no Palco tem o botão **Pedir para falar** na barra da chamada (levantar a mão). A mão aparece no quadro da pessoa ("✋ QUER FALAR").
- O dono, ou quem tem um cargo que pode expulsar, vê o botão **Dar a palavra** no quadro (ou no botão direito) e a pessoa passa a falar; **Tirar do palco** faz o caminho de volta. A mão baixa sozinha quando a palavra é dada.
- Os avisos (mão e palavra) vão assinados com a chave de cada um e com a hora; a palavra só vale se quem deu é o dono ou tem o cargo, com a chave cadastrada nos cargos. Fica só na memória: vence em 90 segundos se o PC de quem deu sair (ele repete o aviso enquanto a pessoa está no canal) e some ao sair da voz.
- Quem tem o ScreenFlow antes da 1.7.0 não vê nem manda a mão e continua ouvindo todo mundo. Num servidor sem dono (e na sala da rede) o Palco continua livre para todos.

## Fundo da câmera
- Em Transmissão, tanto na câmera sozinha quanto na câmera junto da tela: **Fundo da câmera** = Sem efeito, Desfocar o fundo ou Trocar o fundo por uma imagem (PNG, JPG, BMP ou GIF de até 25 MB). Muda na hora, sem parar a transmissão.
- O recorte da pessoa é feito **neste PC**, sem serviço externo: modelo MediaPipe Selfie Segmentation (Apache-2.0, 450 KB, dentro do programa) rodando na CPU pelo ONNX Runtime, no máximo 20 vezes por segundo, com a máscara suavizada no tempo. Se o modelo não abrir, a câmera segue sem efeito (o motivo vai para o log).
- **Custo medido** (Linux, 4 núcleos, quadro 1280×720, só CPU): desfocar ≈ 6,7 ms por quadro e imagem ≈ 2,3 ms (o modelo gasta ≈ 6 ms numa chamada a cada 50 ms); a cópia sem efeito custa 0,3 ms. A câmera sem efeito não passa por nada disso. Num PC Windows real o número muda: o app registra no log a média por quadro (`Fundo da câmera`) para conferir.
- Não usa a GPU nesta versão (ficou só CPU, para funcionar em qualquer PC).

## Cancelamento de ruído do microfone
- Configurações › Voz: **Cancelar ruído do microfone** (desligado por padrão). Usa o RNNoise (Xiph, BSD-3) na CPU, em blocos de 10 ms a 48 kHz, antes do portão de voz, do ganho automático e do Opus. Vale na hora para quem já está na voz.
- A biblioteca vem no pacote `YellowDogMan.RRNoise.NET` (MIT; só a DLL nativa é usada, a chamada é nossa). Se ela não carregar, o microfone segue sem filtro.
- Não vale ainda para as mensagens de voz gravadas. Licenças em `docs/TERCEIROS.md`.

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
- A recusa a expulsos e banidos confere o id que vem no pedido, e esse id é a própria pessoa que diz. Quem foi banido pode pedir com outro id e receber o convite; na sala, o ban continua valendo para o id e a chave antigos, mas a pessoa entra como alguém novo.
- Revisão final: anúncio repetido (mesma hora ou mais velho) por outra origem não troca mais para onde vão os pedidos; a resposta do dono é conferida contra todos os pedidos nossos para servidores dele; no Windows, uma chave fora da curva vinda da rede (pedido de entrada, mensagem direta, troca de chave da sala privada, assinatura dos cargos) agora é recusada em vez de dar erro, e uma pessoa com chave inválida não impede mais a troca de chave da sala privada; as horas assinadas do Palco são esquecidas depois de 2,5 minutos, e o teto de memória não impede mais gente nova de levantar a mão.
- Quem estiver na mesma rede e entrar em um servidor público passa a ter a chave dele: o dono pode expulsar ou banir (cargos), mas não "tirar" a chave. Por isso a opção vem desligada e pede confirmação.

## Diferente da prévia
Na prévia, "Adicionar amigo" era por nome; no app é pela lista de quem está nas suas salas (não existe nome de usuário único sem servidor central).

## Não testado em PCs reais
Pedir para falar no Palco entre dois PCs, fundo da câmera com uma câmera de verdade (qualidade do recorte e uso de CPU), cancelamento de ruído com microfone de verdade, servidor público entre dois PCs (anúncio, pedido e entrada), emojis de servidor entre dois PCs (envio e download da imagem, reações), avisos por canal com mensagens de verdade, grade e Palco entre dois PCs, pedidos de amizade entre dois PCs, status Invisível, atividade com um jogo em tela cheia, atalhos globais com outros programas abertos e o visual no Windows fora das capturas do CI.
