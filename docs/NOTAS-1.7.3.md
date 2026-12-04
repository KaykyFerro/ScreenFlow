# ScreenFlow 1.7.3

Pedidos depois do teste da 1.7.2.

## Escolher o que transmitir antes de entrar ao vivo
- Toda vez que você aperta para transmitir (tela, câmera ou festa, na barra da chamada, na "Voz conectada", na tela Transmitir ou na Visão geral), aparece a janela **O que transmitir**. Ninguém vê nem ouve nada antes de você clicar em **Ao vivo** (ou **Começar a festa**).
- **Tela**: abas **Telas** e **Janelas**, cada uma com miniatura, nome e tamanho. Depois o **Som** (sem som, o som do PC sem a voz da chamada, ou só o som de um app) e a **Qualidade** (resolução e FPS). Ao escolher uma janela, o som já vem marcado como "só o som" do app dela, quando o Windows separa som por app (Windows 10 2004 ou mais novo).
- **Câmera**: qual câmera, a qualidade e o som.
- **Festa**: o que toca (todo o som do PC ou só um app; os que estão tocando aparecem primeiro).
- Trocar de modo com a transmissão no ar também mostra a escolha primeiro; cancelando, nada muda.
- O atalho global de transmissão continua começando direto com as últimas escolhas (é para ser rápido).
- As miniaturas são só para a escolha: ficam no seu PC e não vão para ninguém.

## Rede: Tailscale primeiro
- O chat, a voz e as transmissões preferem o **Tailscale** e só usam o **Radmin VPN** quando o Tailscale não está ligado (a rede local vem depois).
  - Na rede "Automática" (Configurações › Rede), o Tailscale vem antes.
  - Na transmissão, o IP anunciado é o do Tailscale quando ele está ligado. Quem assiste tenta primeiro o Tailscale, depois o Radmin.
  - Se a mesma pessoa chega pelos dois, a sala passa para o caminho do Tailscale na hora e só volta para o Radmin quando o Tailscale para de responder.
  - Os servidores por rede no modo automático usam o Tailscale e o Radmin VPN juntos. Eles também chamam direto os PCs do Tailscale, porque o Tailscale não repassa broadcast. Quem não é do servidor não abre os pacotes, que vão cifrados com a chave dele. O selo do servidor mostra TAILSCALE quando ele está ligado.
- **Instalar o Radmin VPN pelo app**: Configurações › Servidor ScreenFlow tem um cartão do Radmin VPN, ao lado do cartão do Tailscale.
  - O app baixa o Radmin do site oficial, confere a assinatura digital da Famatech e instala; o Windows pede permissão.
  - Já instalado, o botão abre o Radmin.

## Janela e Windows
- **Abrir junto com o Windows** (Configurações › Perfil, em "Aparência e janela"). Ligado, o ScreenFlow abre quando o PC liga, escondido na bandeja.
  - Fica só na sua conta do Windows (HKCU\...\Run) e não pede permissão de administrador.
  - Desligar pelo Gerenciador de Tarefas também vale: o app lê o que está no Windows.
- **Ícone da barra de tarefas na cor do tema**: a janela recebe o ícone no tamanho certo do Windows.
  - Se o ScreenFlow está fixado na barra de tarefas, o atalho fixado passa a usar um ícone na cor do tema, guardado na pasta do app. O botão fixado mostra o ícone do atalho, não o da janela, por isso ele não trocava.
  - O app só mexe em atalhos fixados que abrem este ScreenFlow.exe.
- **"Minha conta" saiu das configurações** porque tinha as mesmas opções do Perfil. Agora a lista abre no Perfil.
- **Largura das colunas do chat**: arraste a divisa entre os canais e a conversa, ou entre a conversa e os membros.
  - A largura fica guardada: canais de 180 a 420 e membros de 200 a 440.
  - A conversa nunca fica com menos de 380. Se a janela ficar estreita, as colunas encolhem sozinhas sem perder a escolha.
  - Duplo clique na divisa volta ao tamanho automático.

## Não testado em PCs reais
- O CI do Windows confere a compilação, os testes e o autoteste.
  - O autoteste cobre o ícone da janela, o .ico do tema com 8 tamanhos e um atalho apontando para o .ico.
  - Também gera as capturas de "O que transmitir" e das colunas do chat.
- Ainda falta testar em PCs reais:
  - As miniaturas de janelas de verdade (jogos em tela cheia podem aparecer pretas na miniatura; a transmissão não muda).
  - O "só o som do app" numa transmissão de tela.
  - A troca do ícone fixado na barra de tarefas (o Windows pode demorar alguns segundos para redesenhar).
  - Abrir com o Windows depois de reiniciar o PC.
  - A preferência pelo Tailscale entre dois PCs com Tailscale e Radmin ligados.
