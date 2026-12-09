# Segurança do ScreenFlow

O que o ScreenFlow abre na rede, o que cada lado prova no handshake e o que ainda está pendente. Vale a partir da
versão seguinte à 1.7.8.

## Firewall do Windows

Cada regra libera **uma porta, um protocolo e só para o `ScreenFlow.exe`** (entrada). Os nomes são os mesmos no
instalador (`installer/ScreenFlow.iss`) e no app (`FirewallRules` em Core e `FirewallManager` em Infrastructure).

| Regra | Protocolo | Porta padrão | Para quê | Quando existe |
|---|---|---|---|---|
| `ScreenFlow controle (TCP 47801)` | TCP | 47801 | Canal de controle de quem transmite (handshake, PIN, pedidos) | Sempre |
| `ScreenFlow mídia (UDP 47800)` | UDP | 47800 | Vídeo, áudio e FEC de quem transmite | Sempre |
| `ScreenFlow descoberta (UDP 47802)` | UDP | 47802 | Sala da rede: descoberta, presença, chat, voz e conversas privadas | Sempre |
| `ScreenFlow arquivos (TCP 47803)` | TCP | 47803 | Arquivos do chat, direto de um PC para o outro | Sempre |
| `ScreenFlow servidor (TCP 47810)` | TCP | 47810 | Servidor embutido: quem transmite e quem assiste (StreamRelay) | Só no PC que é o servidor |
| `ScreenFlow servidor mídia (UDP 47811)` | UDP | 47811 | Servidor embutido: mídia de entrada e saída | Só no PC que é o servidor |
| `ScreenFlow servidor sala (UDP 47812)` | UDP | 47812 | Servidor embutido: sala (RoomRelay) | Só no PC que é o servidor |

- **Não existe mais a regra geral `ScreenFlow (aplicativo)`**, que liberava a entrada em qualquer porta para o exe. A
  instalação, a atualização e o app (sempre que recria as regras, pelo aviso "Corrigir regras" ou "Liberar portas")
  apagam a regra antiga. Enquanto ela existir, o app mostra o aviso "Regra antiga no firewall".
- **Portas mudadas nas Configurações:** as regras usam as portas atuais (o número está no nome). Ao recriar, as regras
  com os mesmos nomes são apagadas antes de criadas (sem duplicar) e as regras das portas padrão também saem.
- **Servidor embutido:** o instalador cria as três regras só com a opção "Este PC é o servidor". No app, elas são
  criadas quando o servidor embutido liga (`ServerService.HostAsync`, um pedido de UAC por abertura do app se faltarem)
  e apagadas quando as regras são recriadas sem o servidor ligado.
- **Desinstalação:** apaga todas as regras acima, a geral antiga e, pelo caminho do programa (`program=`), as que o app
  criou com portas mudadas. Nenhuma regra de outro programa é tocada.
- **Quem assiste não precisa de regra de entrada:** a mídia chega na porta UDP efêmera do viewer porque o primeiro
  pacote (probe) sai do viewer para o host logo depois do `Welcome`, o que abre o estado do firewall/NAT para a
  resposta. Antes ele só saía ~1 s depois.

## Controle remoto do PC

- Mouse, teclado e controle de jogo são aprovados um a um por quem transmite; nada liga sozinho (o controle de jogo
  "sempre ligado" da 1.7.5 saiu). A janela abre sem nada marcado e **Liberar** dá exatamente o que foi marcado.
- Pedidos expiram em 2 min; **Recusar** avisa quem pediu (nota `denied`) e bloqueia novo pedido dessa pessoa (id e nome)
  por 60 s; pedidos repetidos ou de reconexão não geram aviso novo dentro de 2 min.
- Liberação com prazo opcional, conferida a cada segundo; registro na memória de pedidos, liberações, cortes e recusas.
- Tecla de pânico Ctrl+Alt+F12 e "Cortar tudo agora" continuam cortando tudo, inclusive o controle de jogo.
- Detalhes em `docs/CONTROLE-REMOTO.md`.

## Antes da autenticação

Vale para o canal de controle de quem transmite (TCP 47801, `HostSession`) e para o servidor embutido (TCP 47810,
`StreamRelay`).

- **Limite de handshakes** (`ConnectionGate`): no máximo 32 conexões ainda não autenticadas ao mesmo tempo e 4 do mesmo
  IP. A conexão que passa do limite é fechada na hora, sem tarefa nem leitura. A vaga é devolvida quando a prova
  (PIN/senha) confere ou a conexão acaba.
- **Teto das mensagens**: 16 KB antes de autenticar (Hello, Challenge, Auth, Publish, Welcome) e 256 KB depois, como
  antes. O corpo é lido aos pedaços, conforme chega: o tamanho anunciado no cabeçalho não reserva memória sozinho.
- **Prazo do handshake inteiro**, leituras e escritas: 20 s desde a conexão. No servidor embutido, depois do Challenge a
  pessoa ganha 60 s para mandar a senha (dá tempo de digitar). Quem demora mais para digitar o PIN direto num host
  reconecta sozinho com o PIN já digitado.
- **Aprovação de cada pessoa**: no máximo 2 pessoas do mesmo IP esperando a aprovação ao mesmo tempo (cada uma ocupa uma
  vaga de "máximo de pessoas" por até 2 min).
- **Quem erra o PIN/senha** (`FailureThrottle`): 5 erros em 1 min bloqueiam o IP até o fim do minuto; a lista guarda no
  máximo 1024 IPs (os vencidos saem primeiro).
