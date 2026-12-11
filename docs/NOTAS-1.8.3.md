# ScreenFlow 1.8.3 (rascunho, ainda não lançada)

Nada aqui foi testado em um PC Windows de verdade: o que existe é teste automático (Linux e CI do Windows, sem placa de som,
com um monitor no máximo) e leitura do código. A versão em `Directory.Build.props` continua 1.8.2 até a pessoa pedir o lançamento.

## Enquetes de administração

Qualquer membro com a permissão "Abrir enquetes" pode abrir uma enquete de administração (menu de uma pessoa → "Abrir enquete
sobre essa pessoa…"). Ações: passar o dono para a pessoa, silenciar a voz dela por um tempo, tirar a pessoa da chamada de voz por
um tempo, proibir de escrever no chat por um tempo, proibir de ver o chat por um tempo e expulsar.

- **Prazo:** 1 minuto. Ao acabar, vale o placar.
- **Pontos:** o dono vale 2, cada membro 1. Passa com **mais da metade dos pontos de quem pode votar**; no empate, vale o lado em
  que o dono votou. Mínimo de 2 votantes.
- **Por que essa regra:** todo PC precisa conseguir conferir sozinho que a enquete passou (a decisão vai assinada e com as provas
  dos votos "sim"). O prazo não dá para provar entre PCs, por isso a regra é "mais da metade dos que podem votar", e não "mais votos
  a favor do que contra entre os que votaram".
- **Limites:** no máximo 4 enquetes abertas ao mesmo tempo; 2 minutos entre duas enquetes da mesma pessoa; castigos de 1 minuto a 24 h.
- Duas ações a mais: **ensurdecer** a pessoa na chamada por um tempo (ela não consegue voltar a ouvir até acabar) e **modo lento**
  só para ela (uma mensagem a cada 15 s; os outros PCs também deixam de ler a segunda mensagem que vier antes disso).
- Cinco ações que não são só contra uma pessoa (menu da mensagem, do servidor e da pessoa):
  - **Fixar para todos** uma mensagem por um tempo (a fixada só para você continua existindo, e as duas aparecem no alfinete).
  - **Limpar o chat** de um canal: some tudo o que já foi dito nele, em todos os PCs (e do histórico que alguém repassar depois).
  - **Travar um canal** por um tempo: só o dono e quem gerencia o servidor escrevem nele.
  - **Renomear o servidor**: vale até o dono (ou quem gerencia o servidor) mudar de novo, o registro mais novo ganha.
  - **Dar um cargo** a uma pessoa: só cargos sem poderes de administração (nada de expulsar, banir, cargos, servidor); o dono
    pode tirar depois pela tela de cargos, o registro mais novo ganha.
- Ainda sem: modo lento do servidor inteiro e mexer em canais de voz.

## Chat #geral dos servidores

O canal de texto "#geral" deixou de existir nos servidores (a Sala da rede, fora de servidores, continua com ele). Um servidor novo
começa sem canal de texto: o dono cria o primeiro com o botão "+". Servidores antigos que ainda têm mensagens em "#geral" não as
mostram mais (a decisão foi: quem usa o servidor tem que atualizar).

## Três saídas de som

Ajustes → Voz: a saída da **voz da chamada**, a dos **avisos** (campainha, notificações, fim de chamada) e a das **transmissões**.
Se a saída escolhida estiver desligada, o som cai na padrão do Windows. Os avisos seguem a voz por padrão (como antes) e as
transmissões, a padrão do Windows. Trocar a saída das transmissões vale na hora para quem já está assistindo.

Cada função abre a saída com **sessão de áudio própria** (`SessionWasapiOut`, no lugar do `WasapiOut` do NAudio, que usa sempre a
sessão padrão do processo): o Windows pode mostrar "ScreenFlow · Voz da chamada", "· Avisos" e "· Transmissões" como entradas
separadas no misturador, cada uma com o volume dela. **Não verificado no Windows:** que o nome apareça no misturador do Windows 11
(o volume separado vem do identificador da sessão; o nome é um enfeite que o Windows pode ignorar) e que o som toque bem em todos os
dispositivos (o formato é convertido pelo próprio Windows). Se a saída com sessão própria não abrir, o app usa a saída comum.

## GIFs

O app já traz uma chave do KLIPY: quem não colou a própria usa essa, e os GIFs e figurinhas da web funcionam de primeira. Quem colou
a sua continua com ela (e pode voltar para a do ScreenFlow). A chave está no código (`KlipyApi.BuiltInKey`), então fica pública no
repositório; é uma chave grátis só de busca, e se for abusada basta gerar outra no painel do KLIPY.

## Todos os monitores numa transmissão

Com 2 monitores ou mais, "Todos os monitores" aparece na escolha da fonte: uma captura por tela, juntas numa imagem só, na posição em
que o Windows as organiza (o que não é tela fica preto). O mouse remoto anda pela imagem inteira.

- É **um vídeo só** com os monitores lado a lado, não uma transmissão por monitor.
- O tamanho segue a qualidade escolhida em **pixels** (dois 1080p lado a lado em "1080p" saem com cerca de 2,07 milhões de pixels no
  total), com largura máxima de 4096.
- Recorte, áreas tapadas e cursor valem para a imagem junta (a região é escolhida sobre todos os monitores lado a lado).
- Se um dos monitores some, a transmissão trata como perda da captura, como com um monitor só.
- Monitores em GPUs diferentes dependem de a captura do Windows (WGC) aceitar; a reserva (DXGI) não aceita.

## Controle de mídia transmitindo um monitor

Antes, quem assistia só controlava play, pular, voltar e minutagem se houvesse **um** app com som indo junto. Agora, com vários,
fica ligado o que já estava ligado enquanto toca; senão o que está tocando (o das teclas de mídia, se for um deles). Apps cujo som
não vai na transmissão nunca são ligados.

**Volume do app (novo):** quem assiste tem uma barrinha de volume na barra do player que muda o volume do app que está tocando no PC
de quem transmite (o volume do app no misturador do Windows, em todas as sessões de som do app; nunca o do próprio ScreenFlow).
Vale para todo mundo, aparece só quando o host informa o volume, e o host avisa com um toast quem mexeu. Hosts antigos não mostram
a barra (o campo é novo e opcional no protocolo). Tirar apps do som continua pela lista de apps (precisa de "separar o áudio por
app" ligado). Não verificado no Windows: o ajuste do volume em navegadores (vários processos) e em apps da Microsoft Store.
