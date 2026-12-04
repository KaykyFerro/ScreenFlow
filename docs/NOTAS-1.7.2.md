# ScreenFlow 1.7.2

Correções pedidas depois do teste da 1.7.1.

## Chamada e voz
- **Ver a sua própria tela**: transmitindo, o seu quadro na chamada tem o botão "Ver a minha tela". A sua transmissão abre ali como quem assiste vê (resolução, FPS), sem som (para o som do PC não voltar nele mesmo), sem pedir PIN nem aprovação e sem contar como alguém assistindo. Só funciona do próprio PC: a conexão precisa vir dele e trazer uma chave que só o app aberto conhece. Trocar de modo não derruba; encerrar fecha.
- **Ping da voz**: os três pauzinhos da "Voz conectada" agora são um sinal de verdade. Até 80 ms ficam três barras verdes, até 160 ms duas amarelas e acima disso uma vermelha. Os ms aparecem embaixo. É a média do tempo de ida e volta até quem está no canal com você (pelo servidor ScreenFlow, inclui o caminho por ele). Sozinho no canal, ou só com gente em versões antigas (que não respondem ao ping), as barras ficam cinza com "—".
- O botão do mixer saiu da barra da chamada; ele fica no painel pequeno da esquerda.
- A "Voz conectada" mostrava o nome do servidor duas vezes ("Geral · teste · teste").

## Janela e ícones
- O símbolo do ScreenFlow está no botão Início (no lugar da seta). A barra de cima mostra só o nome do app e a versão bem pequena ao lado.
- Os ícones da janela (barra de tarefas) e da bandeja são redesenhados na cor do tema na hora em que o tema muda. O atalho fixado na barra de tarefas continua com o ícone do instalador, porque o Windows não deixa um app trocar o ícone do próprio .exe.
- Popups abertos a partir de botões de ícone (como o mixer da chamada) mostravam o texto em quadradinhos: agora usam a fonte do texto.

## Emojis, GIFs e figurinhas
- A carinha da caixa de escrever abre o painel com **Emojis**, **GIFs** e **Figurinhas**. O botão GIF abre direto nos GIFs.
- **Emojis**: todos os emojis do padrão Unicode (lista pública do unicode.org, até a versão 15.0), por grupo, com busca pelo nome em inglês. Shift+clique põe mais de um sem fechar.
- **GIFs e figurinhas da web** vêm do **KLIPY**, uma biblioteca pública e grátis. A API de GIFs da Tenor (Google) fechou em 30 de junho de 2026 e a da GIPHY é paga, então o KLIPY é a opção grátis que sobrou. Ele pede uma chave grátis de cada app: na primeira vez o painel explica, abre o site do KLIPY (klipy.com/developers) e a pessoa cola a chave, que fica só no PC dela. Quem recebe o GIF não precisa de chave nem de internet: o GIF escolhido é baixado e vai no chat como um anexo comum (aperte Enter para mandar, com texto junto se quiser).
- As suas figurinhas (pacotes, criar e importar) continuam no link "Minhas figurinhas" do painel.
- As regras do KLIPY pedem "Search KLIPY" na caixa de busca; o painel mostra também "Powered by KLIPY".

## Limitações
- O WPF desenha os emojis em uma cor só (o mesmo de antes no chat).
- O ping só aparece com quem também está na 1.7.2 ou mais nova.

## Não testado em PCs reais
- Ver a própria tela durante uma transmissão de verdade, o ping entre dois PCs (Radmin e Tailscale), a troca de ícone na barra de tarefas e na bandeja, e a busca no KLIPY com uma chave de verdade (esta sessão não tem uma). O CI do Windows confere a compilação, os testes, o autoteste (ver a própria tela com PIN e aprovação ligados) e as capturas.
