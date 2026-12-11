# Componentes de terceiros (1.7.0)

| Componente | Para que serve | Licença |
| --- | --- | --- |
| RNNoise (Xiph.Org), pelo pacote NuGet `YellowDogMan.RRNoise.NET` 0.1.9 | Cancelamento de ruído do microfone (só o `rnnoise.dll` é usado) | BSD-3-Clause (RNNoise), MIT (pacote) |
| ONNX Runtime (`Microsoft.ML.OnnxRuntime` 1.29.0) | Roda o modelo de recorte de pessoa na CPU | MIT |
| MediaPipe Selfie Segmentation, versão ONNX de `onnx-community/mediapipe_selfie_segmentation` (`Capture/Models/selfie_segmentation.onnx`, SHA-256 `3241ac4ad8aa35bdaf33946776db29f7c283a413aa0b0dacb9483594b4531aad`) | Separa a pessoa do fundo da câmera | Apache-2.0 (Google) |

Nada disto envia dados para fora do PC: o recorte e o filtro de ruído rodam localmente.

**Wintun 0.14.1** (WireGuard LLC), adaptador virtual da rede privada. A `wintun.dll` de 64 bits vai na pasta `wintun\` do app, **sem modificação**, com o `LICENSE.txt` dela ao lado (a licença, "Prebuilt Binaries License", só permite redistribuir assim, junto de um programa que a use apenas pela API de `wintun.h`, e proíbe usar os nomes WireGuard/Wintun para endossar o ScreenFlow). Não fica no repositório: o CI e quem compila rodam `scripts/fetch-wintun.ps1`, que baixa de `https://www.wintun.net/builds/wintun-0.14.1.zip` e só aceita se baterem o SHA-256 do pacote (`07C25618…EF51`), o SHA-256 da DLL (`E5DA8447…AFCE`) e a assinatura Authenticode da WireGuard LLC (impressão digital `DF98E075…3D45`). O app confere de novo o hash e a assinatura antes de carregar a DLL, sempre pelo caminho absoluto.
Quando entrar, a DLL será baixada no CI com conferência da assinatura Authenticode e de um hash de fonte primária, e esta
página passa a trazer a licença e a versão. A rede privada não usa nenhum código do WireGuard: o protocolo é próprio
([REDE-PRIVADA.md](REDE-PRIVADA.md)).
