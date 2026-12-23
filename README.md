<picture>
  <source media="(prefers-color-scheme: dark)" srcset="assets/repo-card-dark.png">
  <source media="(prefers-color-scheme: light)" srcset="assets/repo-card-light.png">
  <img alt="sift: organizador local de ficheros en .NET 11 NativeAOT" src="assets/repo-card-dark.png">
</picture>

<p align="center">
  <a href="https://huggingface.co/polaper/sift-onnx-models"><strong>Modelos ONNX</strong> (<code>polaper/sift-onnx-models</code>)</a> ·
  <a href="config.example.json"><code>config.example.json</code></a> ·
  <a href="install.sh"><code>install.sh</code></a> ·
  <a href="packaging/arch/PKGBUILD"><code>PKGBUILD</code></a> ·
  <a href="LICENSE"><code>MIT</code></a>
</p>

Organizador local de ficheros compilado en .NET 11 NativeAOT para Linux. Clasifica descargas en una cascada de reglas deterministas y 4 modelos ONNX stripeados, sin GPU ni APIs externas, con 0.0 MB de RAM en reposo mediante `systemd.path`.

---

## Arquitectura y ciclo de memoria

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="assets/architecture-dark.png">
  <source media="(prefers-color-scheme: light)" srcset="assets/architecture-light.png">
  <img alt="Cascada de clasificación y ciclo real de RAM de sift" src="assets/architecture-dark.png">
</picture>

`sift` resuelve primero todo lo determinista en microsegundos y solo carga modelos visuales cuando hace falta.

1. **Capa determinista (0.06 ms p50, 0 modelos cargados).** Lee los primeros 64 bytes del fichero con `stackalloc`, extrae metadatos EXIF/PNG/WebP/RAW con un parser propio sobre `Span<byte>`, inspecciona cabeceras binarias ISO9660/El Torito y revisa el índice interno de `.zip`, `.cbz`, `.cbr` y `.7z` sin extraer a disco.
2. **Capa visual ONNX (4 modelos, 37.0 MB en disco).** Decodifica y escala cada imagen una sola vez a `384x384` con SkiaSharp sobre un buffer de `ArrayPool<float>` y comparte ese tensor entre los modelos necesarios. En archivos `.cbz`, `.cbr` y `.zip` de imágenes muestrea hasta 3 páginas en RAM para distinguir mangas de álbumes de fotos reales y separar contenido NSFW.
3. **Aislamiento de memoria en reposo.** En `watch`, el proceso padre nunca carga `libonnxruntime.so` ni `libSkiaSharp.so` (~20 MB fijos). Cuando llegan imágenes, lanza un subproceso `--vision-worker` con `EnableCpuMemArena = false` y lo cierra al acabar la ráfaga. Combinado con `systemd.path` y `--exit-after-idle`, el padre también se cierra y deja el sistema en 0 procesos y 0.0 MB de RAM.

---

## Qué clasifica

| Tipo | Mecanismo | Carpetas destino |
| :--- | :--- | :--- |
| ROMs y parches | Extensiones por consola, cabeceras binarias (`PFS0`, `MComprHD`, `PSP GAME`, `PLAYSTATION`, `Wii`/`GC`) e inspección de `.zip`/`.7z` | `ROMs/<Consola>` |
| Fotos de cámara | Formatos RAW (`.arw`, `.cr3`, `.nef`, `.dng`, `.raf`) y EXIF con `cameraModelAllowlist` opcional | `Fotos-Camara` |
| Capturas y gráficos | Patrones de nombre, metadatos `Software` de capturadores, `.svg` y clase `not_painting` | `Capturas`, `Imagenes/Graficos-UI` |
| Imágenes y NSFW (real y 2D) | Router `anime_real` más `nsfw_general` o `anime_cls` y `anime_rating` (ecchi y NSFW juntos) | `Imagenes/General`, `Imagenes/Anime`, `Imagenes/NSFW/Real`, `Imagenes/NSFW/Anime`, `Imagenes/Revisar` |
| Mangas y páginas sueltas | Clase `comic` en imágenes y muestreo en memoria de `.cbz`, `.cbr` y `.zip` | `Mangas`, `Mangas/NSFW`, `Mangas/Paginas`, `Mangas/Paginas/NSFW` |
| Resto de ficheros | Magic bytes, cabeceras El Torito y extensiones | `Videos`, `Audio`, `Documentos`, `Instaladores`, `Modelos-IA`, `Torrents`, `Comprimidos` |

---

## Modelos ONNX stripeados

Alojados en [polaper/sift-onnx-models](https://huggingface.co/polaper/sift-onnx-models) y reproducibles con [tools/strip_models.py](tools/strip_models.py). Todos comparten entrada `image: float32[1, 3, 384, 384]` en `[-1, 1]` y salida `probs: float32[1, N]` con `Softmax` fusionado.

| Modelo | Rol | Original | Stripeado | CPU | Deriva máx. |
| :--- | :--- | ---: | ---: | ---: | ---: |
| `anime_real.onnx` | Foto real frente a 2D/anime | 16.82 MB | 8.48 MB | 2.8 ms | 0.00094 |
| `anime_cls.onnx` | `3d`, `bangumi`, `comic`, `illustration`, `not_painting` | 16.84 MB | 8.49 MB | 2.7 ms | 0.00158 |
| `anime_rating.onnx` | `safe`, `r15`, `r18` | 16.83 MB | 8.48 MB | 3.3 ms | 0.00063 |
| `nsfw_general.onnx` | `nsfw`, `safe` (Marqo ViT-tiny) | 22.45 MB | 11.56 MB | 15.8 ms | 0.00033 |
| **Total** | | **72.94 MB** | **37.00 MB** | | **< 0.16%** |

---

## Rendimiento medido

Mediciones reales en Linux x86-64 (12 hilos, AVX-512) con el binario NativeAOT de 8.7 MB.

| Métrica | Valor |
| :--- | :--- |
| Arranque en frío (`sift --help`) | 2.17 ms |
| Fast-path p50 (reglas y EXIF) | 0.06 ms |
| Scan completo en frío sobre 193 ficheros reales | 2.23 s (86.6 ficheros/s) |
| RAM en reposo con `systemd.path` | 0.0 MB (0 procesos) |
| RAM del proceso `watch` padre (sin ONNX ni Skia) | 19.9 MB |
| RAM en ráfaga activa (padre más worker aislado) | 134.7 MB |
| Pico máximo con los 4 modelos cargados a la vez | 169.1 MB |

---

## Instalación

Requiere .NET 11 SDK si compilas desde fuente. El instalador trabaja en `~/.local` sin `sudo` y descarga los modelos stripeados desde Hugging Face si no existen en `models/`.

```bash
git clone https://github.com/AlPeFe/sift.git
cd sift

# Instala binario NativeAOT, modelos, config XDG y systemd.path (0.0 MB en idle)
./install.sh --watch ~/Descargas --enable

# Varias carpetas a la vez
./install.sh --watch ~/Descargas --watch ~/Capturas --enable

# Desinstalar (no toca los ficheros organizados)
./uninstall.sh
```

En Arch y CachyOS se puede empaquetar con [packaging/arch/PKGBUILD](packaging/arch/PKGBUILD) mediante `makepkg -si`.

---

## Uso rápido

```bash
# Vista previa sin mover ficheros
sift scan ~/Descargas

# Organizar y guardar lote en el journal para poder deshacer
sift organize ~/Descargas

# Revertir el último lote
sift undo

# Vigilar las carpetas definidas en watchTargets (~/.config/sift/config.json)
sift watch

# Inspeccionar un fichero concreto (magic bytes, EXIF y probabilidades ONNX)
sift inspect archivo.jpg

# Medir latencia y ciclo de RAM
sift bench ~/Descargas --runs 20
```

Ejemplo mínimo de `watchTargets` en `~/.config/sift/config.json`:

```json
{
  "watchTargets": [
    { "source": "~/Descargas", "destination": "~/Descargas" },
    { "source": "~/Capturas", "destination": "~/Descargas" }
  ]
}
```

Tras editar `watchTargets`, regenera `sift.path` con:

```bash
sift install-service && systemctl --user daemon-reload && systemctl --user restart sift.path
```

---

## Seguridad

- Verificación SHA-256 *fail-closed* de cada `.onnx` contra `models/manifest.json` antes de pasarlo a ONNX Runtime.
- Rechazo de symlinks, FIFOs y dispositivos mediante Linux `statx(AT_SYMLINK_NOFOLLOW)` antes de abrir cualquier fichero.
- Confinamiento estricto dentro de la carpeta destino, bloqueando `..`, rutas absolutas y directorios destino que sean symlinks.
- Protección frente a zip bombs (límite real de 25 MB por página y 50 MB por archivo muestreado) e image bombs (`<= 20,000 px`, `<= 100 MP`).
- Detección de duplicados exactos por SHA-256, permisos `0600` en journal y configuración, escape `systemd.syntax`, `NoNewPrivileges=yes` y sanitizado anti-ANSI en consola.

---

## Licencia

Código de `sift` bajo licencia [MIT](LICENSE). Los modelos derivados en [polaper/sift-onnx-models](https://huggingface.co/polaper/sift-onnx-models) conservan las licencias originales de Marqo (Apache-2.0) y DeepGHS (MIT y OpenRAIL).
