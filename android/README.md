# ScreenFlow no celular (Android)

Primeira versão do app de celular: **assistir à transmissão de um PC** (vídeo H.264/HEVC e som), na mesma rede, pelo Radmin,
pelo Tailscale ou pela rede privada do ScreenFlow.

- Download: [ScreenFlow-Android.apk](https://github.com/Morfy3D/ScreenFlow/releases/latest/download/ScreenFlow-Android.apk)
  (gerado pelo GitHub Actions, `.github/workflows/android.yml`, e anexado à release mais recente).
- Instalar: abra o arquivo no celular e permita "instalar apps desconhecidos" para o navegador ou o gerenciador de arquivos.
- Usar: digite o IP do PC que está transmitindo (o mesmo que os PCs usam), a porta (47801) e o PIN, se houver; toque em
  **Assistir**. Voltar fecha a transmissão.

## Como funciona

O app usa o `ScreenFlow.Core` e o **mesmo** `ViewerSession` do PC (incluído por link, não copiado): handshake, PIN, prova de
identidade do PC, criptografia, FEC e reenvio são os do PC. Só três peças são do Android (`Platform/`): o vídeo vai do
MediaCodec direto para a tela, o som é Opus (Concentus) num AudioTrack, e a chave de cada PC fica guardada no celular como no PC.

## O que ainda não existe (e não deve ser anunciado como existente)

- Transmitir a tela do celular, câmera junto com a tela, controle remoto, chat, sala/voz, servidores e enquetes.
- Aviso de ligação no celular e o "modo vinculado ao PC" (receber o que chega ao PC). O desenho previsto é o celular ter chave
  própria autorizada pelo PC, nunca uma cópia da identidade do PC.
- AV1 (o app pede só H.264/HEVC ao PC).
- **Nada foi testado num celular de verdade.** O código compila no CI; o decoder e o som não foram vistos rodando.
- O APK é assinado com a chave de depuração gerada no CI: cada build tem uma assinatura diferente, então para atualizar é
  preciso desinstalar a versão anterior.
