# Mirra para Linux

O Mirra junta o celular Android com o PC: abre os aplicativos do celular em janelas do computador, usa a câmera dele como webcam e troca arquivos, avisos e som, tudo pela rede da sua casa. Funciona melhor no KDE Plasma 6 e no COSMIC.

Não usa o scrcpy. O app do celular e o programa do PC são próprios, e a ligação entre os dois é cifrada.

## O que ele faz

- **Apps em janela:** cada app do celular abre na própria janela, com a tela do celular apagada. Também dá para espelhar a tela inteira.
- **Câmera como webcam:** aparece como "Mirra" nos programas de chamada, com enquadramento automático no rosto, limpeza do granulado e o efeito Realce.
- **Arquivos:** no celular, Compartilhar → Mirra. Eles caem na pasta Downloads do PC.
- **Avisos do celular** no PC.
- **Música:** o que toca no celular aparece no PC, com os controles.
- **Central** na bandeja, com os botões rápidos do celular.

## Requisitos

- Linux de 64 bits com PipeWire. No KDE Plasma 6 e no COSMIC tudo se encaixa na tela. No X11 também abre. Em ambientes como o GNOME, quem escolhe o lugar da central é o sistema.
- Processador com AVX2 (a maioria dos feitos desde 2015) e placa de vídeo com OpenGL 4.3.
- Celular com Android 8 ou mais novo.

No Arch e derivados, com o sistema atualizado:

```
sudo pacman -S --needed qt6-webengine layer-shell-qt kstatusnotifieritem kguiaddons kglobalaccel kwindowsystem ffmpeg libva libpipewire libpulse xdg-user-dirs polkit android-tools
```

No Pop!_OS 26.04 e no Ubuntu da mesma versão:

```
sudo apt install libavcodec62 libavformat62 libavutil60 libegl1 libkf6globalaccel6 libkf6guiaddons6 libkf6statusnotifieritem6 libkf6windowsystem6 liblayershellqtinterface6 libopengl0 libpipewire-0.3-0t64 libqt6core6t64 libqt6dbus6 libqt6gui6 libqt6webenginecore6 libqt6webenginewidgets6 libqt6widgets6 libswresample6 libswscale9 libva2 libwayland-client0 xdg-user-dirs adb
```

Os atalhos de teclado funcionam sozinhos no KDE, no COSMIC e no GNOME. Nos outros ambientes, crie-os nas configurações do sistema com os comandos `mirra --atalho central` e `mirra --atalho espelhar`.

Para usar a câmera como webcam, instale também `v4l2loopback-dkms` e os headers do seu kernel (por exemplo, `linux-headers`). Na primeira vez, o Mirra pede a senha do PC para ligar a câmera virtual.

O Mirra foi feito no CachyOS (KDE) com um Galaxy S26 Ultra e também testado no Pop!_OS 26.04 (COSMIC). GNOME, outras distribuições e outros celulares ainda não foram testados.

## Como usar

1. Baixe `Mirra-linux-x64.tar.gz` em [Releases](https://github.com/finjackin1/Mirra-linux/releases) e extraia.
   O pacote pronto é para o Pop!_OS 26.04 e o Ubuntu da mesma versão (FFmpeg 8). No Arch e derivados, que já usam o FFmpeg 9, siga [Como compilar](#como-compilar).
2. Dentro da pasta, rode `./instalar.sh`. Ele põe o Mirra no menu, só para o seu usuário.
3. No celular, ligue a **Depuração USB** nas Opções do desenvolvedor.
4. Abra o Mirra e ligue o celular no cabo USB. Aceite a autorização que aparece no celular. O Mirra instala o app e pareia sozinho.

Depois disso o cabo não é mais necessário: basta os dois estarem na mesma rede.

Se você usa firewall, libere na rede local as portas 47910 e 47911 (TCP) e 47912 (UDP).

Os ajustes ficam em `~/.local/share/mirra`. Para desinstalar, feche o Mirra e apague `~/.local/lib/mirra`, `~/.local/bin/mirra`, `~/.local/share/mirra` e `~/.local/share/applications/io.github.finjackin1.Mirra.desktop`. No celular, desinstale o app Mirra.

## Como compilar

Precisa do [SDK do .NET 10](https://dotnet.microsoft.com/download), `base-devel`, `cmake`, `ninja` e `extra-cmake-modules`, além dos requisitos acima.

```
git clone https://github.com/finjackin1/Mirra-linux.git
cd Mirra-linux
```

O app do celular precisa do JDK 17 ou mais novo e do SDK do Android (`platforms;android-34` e `build-tools`):

```
export JAVA_HOME=/caminho/do/jdk ANDROID_HOME=/caminho/do/sdk
ferramentas/compilar-app.sh
ferramentas/compilar-motor.sh
```

Quem não quer compilar essa parte pode copiar `Mirra.apk` e `mirra-motor.jar` da pasta `android` do pacote pronto para `android/bin`. Um app compilado por você é assinado com a sua chave, e o Android só o instala depois de remover o outro.

Por fim:

```
./instalar.sh
```

Para só montar a pasta do programa, sem instalar: `ferramentas/empacotar.sh` (sai em `dist/Mirra`).

## Licença

GPLv3, veja [LICENSE](LICENSE). Componentes de terceiros em [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt).
