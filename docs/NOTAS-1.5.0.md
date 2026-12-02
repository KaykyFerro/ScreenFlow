# ScreenFlow 1.5.0

A 1.5.0 transforma a sala da rede num lugar para conversar de verdade: servidores por rede do Radmin, conversas
privadas cifradas, arquivos, mensagens de voz e figurinhas. A voz ficou mais alta e o som ganhou um mixer próprio.

Este texto serve de nota do release. O que foi conferido no CI e o que ainda precisa de PCs reais está no fim.

## Novidades

### Servidores por rede do Radmin

- Barra de servidores no chat, como no Discord: a sala da rede primeiro e depois cada servidor, com iniciais, cor,
  mensagens novas, quem está na voz e o estado da conexão.
- Quem digita o nome e a senha da mesma rede do Radmin cai no mesmo servidor, sem ninguém mandar nada. Também dá para
  entrar por convite (código `SF2-…`) ou criar um servidor novo.
- Cada servidor tem os próprios canais de texto e de voz, as pessoas, a conversa e o rascunho. A voz fica ligada em um
  servidor por vez.
- O que passa num servidor vai lacrado com a chave dele (AES-256-GCM). Quem está em outra rede do Radmin não abre
  nada, mesmo vendo os mesmos PCs. O histórico de cada servidor fica cifrado neste PC.

### Conversas privadas

- Botão **Mensagem** nas pessoas, no menu da voz e no clique direito.
- Cada conversa usa uma chave só das duas pessoas (ECDH P-256 + HKDF, AES-GCM). A chave pública de cada pessoa é fixada
  na primeira conversa. Se ela mudar, a conversa fica bloqueada até você aceitar, com um código de segurança de 20
  números para conferir com a outra pessoa.
- Confirmação de entrega, fila de envio com novas tentativas, não lidas, busca e avisos na bandeja e no Windows.
- O histórico e a lista de conversas ficam cifrados neste PC.

### Arquivos pelo chat

- Anexe até 10 arquivos por vez (botão, arrastar ou Ctrl+V), com até 4 GB cada, nos canais e no privado.
- O arquivo fica no PC de quem mandou e vem direto de lá pela porta **TCP 47803**, cifrado. A chave só vai dentro da
  mensagem.
- Download na pasta que você escolhe, com progresso, velocidade, pausar, continuar de onde parou (também depois de
  fechar o ScreenFlow), cancelar e fila de 3.
- O SHA-256 é conferido no fim. Arquivos recebidos ganham a marca de "veio da internet" e nunca abrem sozinhos;
  programas e scripts só aparecem na pasta.
- Vídeos do chat tocam numa janela do ScreenFlow.

### Mensagens de voz

- Botão de microfone no chat: grava com relógio e onda ao vivo, pausa, ouve antes de mandar ou descarta. Até 5 minutos.
- Player no chat com a onda (clique para pular), ±5 s e velocidade 1×, 1,5× e 2× sem mudar o tom.
- Nos canais e no privado (no privado, cifrada só para os dois).

### Figurinhas

- Painel ao lado da caixa de escrever: recentes, favoritas, pacotes e busca.
- Criador de figurinhas: imagem, GIF, WebP (também animado) ou vídeo; recorte, tamanho, tirar fundo de cor lisa,
  trecho, quadros por segundo, repetições e som (de um arquivo ou do próprio vídeo).
- Figurinhas paradas, animadas e com som, mandadas na sala e no privado.
- Pacotes `.sfpack` para exportar e importar.
- Em **Configurações › Voz e sala › Figurinhas**: animar no chat, tocar o som sozinho e os limites das que você cria.

### Voz mais alta e mixer

- A voz baixa tinha uma causa: ela saía no nível que o microfone entregava, e nada subia esse nível. Agora o microfone
  tem volume próprio (−12 a +24 dB), ganho automático que só aprende com a fala, compressor leve e limitador.
- Quem recebe tem um nivelador, que sobe quem chega baixo (até +12 dB), e o fim do mix tem limitador.
- O buffer da voz não aumenta mais o atraso a cada fim de frase, e o som entra e sai sem estalos.
- **Mixer com 3 volumes**: Voz, Transmissões e Sons do aplicativo, cada um de 0 a 100% com mudo, nas Configurações e no
  botão rápido da voz. O volume do Windows não é tocado.

### Transmissão e janela

- **Várias transmissões em grade**: assista até 6 transmissões ao mesmo tempo. Cada uma abre no seu player, e
  **Organizar em grade** põe todas lado a lado no monitor. Só uma toca o som por vez: a última em que você clicou ou
  mexeu no volume.
- Quem assiste segue sozinho a troca de quem transmite entre tela, câmera e festa de música (botão **Trocar**, ou parar
  e começar outra em até 3 minutos), direto ou pelo servidor. Quem volta não precisa pedir aprovação de novo.
- Minimizar deixa o ScreenFlow na barra de tarefas. Só o X leva para a bandeja.

### Segurança

- Senhas, PIN e convites ficam cifrados nas configurações com a proteção da conta do Windows (DPAPI). As configurações
  antigas são convertidas uma vez, na primeira abertura.
- Revisão de segurança da versão: mais tipos de arquivo perigosos que nunca abrem pelo app (também quando o nome é trocado
  ao salvar), limite de conversas privadas novas abertas por outras pessoas, nomes de figurinhas e pacotes sem caracteres
  invisíveis e o atualizador para de baixar se o arquivo passar do tamanho anunciado.

## Compatibilidade

- O instalador libera a porta nova **TCP 47803** (arquivos do chat): quem atualiza recebe um pedido de permissão do
  Windows, uma vez. Se a regra faltar, o sininho do app oferece liberar.
- Versões antigas veem um aviso para atualizar no lugar dos arquivos, mensagens de voz e figurinhas.
- Configurações da 1.4.1 abrem sem perder nada.

## Limites conhecidos

- Um arquivo só baixa enquanto quem mandou estiver online e o arquivo não mudou no PC dele (fica compartilhado por 30
  dias).
- Uma mensagem de voz ou figurinha só chega se quem mandou, ou alguém que já baixou, estiver online.
- A prévia e a reprodução de vídeos do chat dependem dos codecs do Windows, e o vídeo toca fora do mixer, com volume
  próprio.
- Fora dos servidores, das conversas privadas e da sala privada, a sala da rede continua contando com o túnel do Radmin
  VPN ou do Tailscale.

## O que foi testado

No CI do Windows (Windows Server 2025, placa de som virtual, sem placa de vídeo) e do Linux, no último commit do PR:

- 719 testes automatizados passando: 693 do núcleo (no Windows e no Linux) e 26 só do Windows (mixer, limitador e
  reprodução dos sons do app).
- Autoteste do app publicado, entre duas salas no mesmo PC: festa de música e controles de quem assiste, troca de modo
  com alguém assistindo, sala da rede (chat, fotos, imagens, voz, canais e sala privada), festa e mensagem privada pelo
  servidor ScreenFlow, dois servidores por rede na mesma porta, mensagem de voz, figurinhas (GIF e WebP), som do PC por
  app e corte da captura na GPU.
- Capturas de todas as telas, inclusive as novas, e o instalador gerado.
- O programa do servidor instalado de verdade como serviço do systemd num Linux.

**Ainda não foi testado em PCs reais**: tudo o que depende de duas máquinas, de microfones e placas de som de verdade e
de GPUs. A lista completa está em [ROADMAP.md](ROADMAP.md), em "Ainda não testado".
