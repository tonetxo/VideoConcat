# VideoConcat Extension - Estado Actual

**Última actualización:** 27 de noviembre de 2026 (v2.6.0)

## Goal

Extensión para SwarmUI que permite concatenar múltiples secciones de video con coherencia temporal. Cada sección continúa desde los últimos frames de la sección anterior, soportando diferentes prompts por sección, crossfade transitions, color matching y temporal blending.

## Instrucciones

- La extensión aparece en la UI como grupo "Video Concatenation" con toggle
- Se habilita cuando "Section Prompts" tiene contenido separado por `|||`
- La extensión debe:
  1. Correr DESPUÉS del paso de generación de video (prioridad 11.5)
  2. Tomar el primer video (de Text2Video o Image To Video) como input
  3. Generar videos de continuación para cada prompt usando un modelo Image2Video
  4. Aplicar crossfade transitions entre videos
  5. Aplicar color matching y temporal blending
  6. Concatenar audio con crossfade

## Modos de Operación

### Image2Video (comportamiento original)
- Seleccionar modelo en "Video Model" (Image2Video)
- El primer video se genera con Image To Video
- Las continuaciones usan el mismo modelo

### Text2Video (nuevo)
- Seleccionar modelo Text2Video como modelo principal (Mochi, LTXV, HunyuanVideo, Wan, Cosmos, MiniMax H3)
- El primer video se genera directamente desde texto
- **Opcional** para modelos unificados T2V+I2V (`LTX-Video`, `LTX-Video 2`, `MiniMax H3`, `HunyuanVideo 1.5`, `Wan 2.2 5B`), que reutilizan automáticamente el modelo principal y su grafo de carga `Base`
- **Requerido** solo para modelos T2V puros (`Mochi`, `HunyuanVideo 1.0`, `Wan 2.1 T2V`, `Cosmos Text2World`): seleccionar un modelo Image2Video en "Extension Model"
- Las continuaciones usan el Extension Model (o el modelo principal en familias unificadas)

## Flujo de Prompts

1. **Video 1**: Se genera con Image To Video usando el prompt principal
2. **Videos 2+**: Se generan con los prompts de "Section Prompts", separados por `|||`
   - `sectionPrompts[0]` → Video 2
   - `sectionPrompts[1]` → Video 3

Ejemplo: `Section Prompts = "A cat running|||A cat jumping"`
- Video 1: prompt principal de Image To Video
- Video 2: "A cat running"
- Video 3: "A cat jumping"

## Arquitectura

```
src/Extensions/VideoConcat/
├── VideoConcatExtension.cs      # Registro de extensión y parámetros
├── VideoConcatenator.cs         # Orquestación core de concatenación
├── VideoModelCapabilities.cs    # Capacidades por modelo, alineación y resolución
├── ContinuationRefiner.cs       # Refiner con upscale latente en continuaciones
├── CaptionModels.cs             # Lista modelos de visión Ollama / llama.cpp para Auto Caption
├── README.md                    # Documentación
├── STATE.md                     # Este archivo
└── comfy_node/
    └── video_concat_nodes.py    # Nodos ComfyUI personalizados
```

## Completado ✅

1. ✅ Toggle del grupo funcional
2. ✅ Lógica de prompts corregida
3. ✅ Crossfade transitions implementadas
4. ✅ Color matching usando frames de transición como referencia
5. ✅ Temporal blending solo en zonas de transición
6. ✅ Audio crossfade con overlap blending (no fade in/out)
7. ✅ Modos configurables de transición
8. ✅ RTX Video Super Resolution node integration (2x upscale)
9. ✅ VideoFastSave node with NVENC GPU acceleration
10. ✅ Auto Caption con modelos de visión de Ollama / llama.cpp (sustituye a Florence 2, v2.3.0)

## Parámetros

| Parámetro | Tipo | Default | Descripción |
|-----------|------|---------|-------------|
| `Section Prompts` | string | "" | Prompts para videos 2+, separados por `\|\|\|` |
| `Section Durations` | string | "" | Frames por sección (el 1.er valor es placeholder de vídeo 1; el vídeo 1 usa `Video Frames`/`Text2Video Frames`) |
| `Final End Image` | Image | null | Imagen en la que termina la última sección |
| `H3 Guide Frames` | int | 0 | Solo MiniMax H3: frames de la sección anterior anclados al inicio de cada continuación (5, 22, 39...) |
| `Transition Frames` | int | 12 | Frames para crossfade entre secciones |
| `Transition Mode` | string | "crossfade" | crossfade, fade_to_black, fade_to_white, dissolve |
| `Frame Mode` | string | "exclude_overlap" | include_overlap (video + largo, solo con solape de 1 frame; si no, usa exclude_overlap), exclude_overlap (largo combinado) |
| `Enable Color Matching` | bool | true | Match de color entre secciones |
| `Color Match Strength` | double | 0.5 | Intensidad del color matching (0-1) |
| `Enable Temporal Blending` | bool | true | Blending temporal en transiciones |
| `Temporal Blend Strength` | double | 0.5 | Intensidad del blending (0-1) |
| `Enable Audio Fade` | bool | true | Crossfade de audio en transiciones; desactivado, las secciones se unen con corte seco y sin perder la sincronía |
| `Audio Crossfade Frames` | int | 8 | Frames de video (convertidos a samples automáticamente) |
| `Extension Model` | T2IModel | "" | Modelo Image2Video para continuar secciones (opcional en T2V+I2V unificados, requerido en T2V puros) |
| `Enable Fast Save` | bool | true | Obsoleto y oculto, sin efecto: lo guarda el guardado de vídeo normal de SwarmUI |
| `Enable RTX Upscale` | bool | false | Aplicar upscaling 2x RTX VSR (computacionalmente costoso) |
| `Enable Auto Caption` | bool | false | Describe el último frame de cada sección y lo antepone al prompt de la siguiente |
| `Auto Caption Model` | string | "None" | Modelo de visión: `ollama/<nombre>` o `llamacpp/<id>` (requerido si Auto Caption está activo) |
| `Auto Caption Instruction` | string | "" | (Avanzado) Instrucción para el modelo; vacío = instrucción por defecto |

## Flujo de Trabajo

1. **Prioridad 11:** Image To Video genera Video 1
2. **Prioridad 11.5:** VideoConcat:
   - Para cada sección adicional:
     - Extrae últimos N frames del video anterior
     - Genera nuevo video continuando desde esos frames
     - Aplica color matching con frames de referencia
   - Concatena todos con `VideoCrossFadeTransition`
   - Aplica temporal blending en transiciones
   - Concatena audio con `AudioCrossFade`
   - **Aplica RTX Video Super Resolution** (2x upscale calidad ULTRA, opcional)
3. **Prioridad 100:** el guardado final de SwarmUI guarda el vídeo (respeta `Video Format`)

## Notas Técnicas

- Crossfade elimina cortes bruscos entre videos
- Color matching usa frames cercanos, no videos completos
- Temporal blending solo en boundaries, no en todo el video
- Audio crossfade usa overlap blending, no fade in/out aislados

### Refiner latent upscale en continuaciones

- En Text2Video, si el Refiner usa `Refiner Upscale` != 1 con `latentmodel-...` (MiniMax H3, LTXV2, Hunyuan Video 1.5), las
  continuaciones se generan a la resolución base y luego `ApplyContinuationRefine` hace upscale latente + KSampler desde
  `round(steps * (1 - RefinerControl))`, igual que el paso Refiner del core para el vídeo 1.
- Antes se generaban con todos los pasos a la resolución ya escalada (~5x más lento por paso en H3).
- El conditioning I2V se re-ancla a la resolución escalada con el último frame original: H3 `SwarmMiniMaxH3AddKeyframes`,
  LTXV2 `LTXVCropGuides` + `LTXVImgToVideoInplace`, Hunyuan 1.5 reconstruye `HunyuanVideo15ImageToVideo`.
- Requiere que el Extension Model sea de la misma clase que el modelo principal; el Refiner Model alternativo no se aplica.

### Final End Image (v2.4.0)

- `Video End Image` del core solo llega al vídeo 1 (`WorkflowGeneratorSteps.cs`), así que quedaba en la primera unión, no al final.
- El parámetro `Final End Image` se pasa como `VideoEndImage` solo a la última sección. Modelos sin soporte (`SupportsEndImage`) lanzan error.
- Color matching: la última sección usa `VideoColorMatch` en modo `fade_out` para no alejar el último frame de la imagen.
- Refiner latente: H3 vuelve a pasar `last_frame` a `SwarmMiniMaxH3AddKeyframes`, porque el nodo reemplaza los keyframes. LTXV2 añade otro `LTXVAddGuide` tras `LTXVCropGuides`. Hunyuan 1.5 no soporta end frame.

### H3 Guide Frames

- Con H3 el keyframe de core (`SwarmMiniMaxH3AddKeyframes`) es de un solo frame, sin información de movimiento, y el solape es de 1 frame, así que cualquier diferencia se ve como un corte.
- `H3 Guide Frames` (`17k+5`, 0 = desactivado) ancla los últimos N frames de la sección anterior con `MiniMaxH3AddGuide` en el frame 0, y `_overlapFrames` pasa a N: el crossfade, el color match y el audio ya usan ese valor.
- `CreateImageToVideo` crea también el sampler, así que `ReplaceH3KeyframesWithGuide` reconecta el grafo después y elimina el nodo de keyframes. A core solo le llega un frame, porque sin referencias lo pasa al codificador de texto como imágenes.
- El nodo de keyframes reemplaza los keyframes y las guías se codifican a la resolución base, así que el Refiner latente las rehace sobre el conditioning sin keyframes. `Final End Image` se ancla con otra guía en el frame -1.
- Pendiente de validar con GPU, sobre todo con el modelo Ref: combinar guías y referencias no es un flujo oficial de ComfyUI.

### RTX Video Super Resolution, Limpieza de Caché y Arquitectura (v2.5.0 → v2.6.0)

- **`RTXVideoSuperResolution` (ComfyUI V3)**: envía `strength: 1.0` e `image_encoding: "8-bit RGB"` además de `resize_type.scale = 2.0` y `quality = "ULTRA"`, actualiza `result.Width` y `result.Height` al 2x redondeado a múltiplo de 8 (`MidpointRounding.ToEven`), e inserta `VideoCacheCleanup(unload_models=true, free_memory=true)` justo antes del upscale para liberar también el allocator CUDA antes de `nvvfx` en GPUs de 16 GB VRAM.
- **`VideoCacheCleanup` inline y `only_if_dynamic`**: sus valores por defecto en el nodo son `unload_models=True, free_memory=True` (para limpiar dinámicos `comfy-aimdo` y fragmentación CUDA antes de RTX VSR y antes de `True Final Save`). Entre secciones usa `only_if_dynamic=True` para descargar solo cuando hay modelos dinámicos activos, evitando penalizar modelos estáticos que ya caben en VRAM.
- **Reutilización y refactorización modular**:
  - `VideoModelCapabilities.cs` concentra compatibilidad (`SupportsDirectI2VContinuation`, `ResolveContinuationModel`, `SupportsEndImage`, `UsesMultiFrameStart`, `SnapH3GuideFrames`, `GetValidTransitionFrames`).
  - `ContinuationRefiner.cs` concentra el Refiner con upscale latente en continuaciones (reutilizando nodo `"27"` / `NodeHelpers`).
  - `VideoConcatenator.cs` memoriza `LoadFinalEndImage`, preserva `HasFixedMediaLen` en Wan multiframe, respeta `genInfo.Frames` (alineado H3), cablea `VideoAutoCaption` usando `genInfo.Clip.Path` sobre todos los `LTXVConditioning` de la sección y ajusta los logs detallados a `Logs.Debug`.
- **`CaptionModels.cs`**: `List()` aplica single-flight (`SemaphoreSlim`) + `Task.WhenAll`, filtra nombres vacíos, permite inyección en tests (`JsonFetcher` / `ResetCache`) y registra el backend fallido en `Logs.Debug`.
- **Nodos Python `video_concat_nodes.py` v2.6.0**:
  - `VideoCrossFadeTransition`: vectorizado en GPU/CPU (`torch.empty`, validación de dimensiones `H,W,C`, `dissolve` en dispositivo destino, `_smooth_seam` clonando solo la ventana de costura).
  - `VideoColorMatch`: `torch.var_mean(..., correction=0)` sin `NaN`, transformación afín fusionada con `torch.addcmul` + `.clamp_`, guardas de batch vacío y `fade_out` de 1 frame.
  - `VideoTemporalBlend`: preserva el `dtype` de entrada (p. ej. `float16`).
  - `AudioCrossFade`: preserva contrato 3D `(B, C, T)` (y 2D si las entradas son 2D), remuestrea `audio_b` si cambia `sample_rate`, alinea dispositivo/dtype, acota `trim` y soporta canales no múltiplos.
  - `VideoFastSave`: streaming por pipe (`Popen`) con drenaje concurrente de `stderr`, `kill()`+`wait()` en timeout, helper `_nvenc_video_args`, recorte RGBA, audio 1D/3D, `RuntimeError` si falla `ffmpeg`, `-movflags +faststart` en MP4 y soporte `av1_nvenc-mp4`.
  - `VideoAutoCaption`: logging con `logging.getLogger("VideoConcat")` y tiempos de latencia, validación URL anti-SSRF (bloquea link-local y respuestas >1 MiB), timeout 180 s e `IS_CHANGED` para invalidar caché tras fallos de servidor.
- **Parche core NVENC y entorno**:
  - `SwarmSaveAnimationWS.py` y `T2IParamTypes.cs` (protegidos con `--skip-worktree`, ver `NVENC_PATCH_NOTES.md`): `h264_nvenc-mp4`/`h265_nvenc-mp4`/`av1_nvenc-mp4`, flags BT.709 full-range y streaming `uint8` + `memoryview`.
  - Eliminado `pynvml` redirector en el `venv` de ComfyUI dejando `nvidia-ml-py 13.590.48` (0 `FutureWarning`), y verificado enlace PCIe Gen 5 x16 real a `53.44 GB/s` H2D.
- **Tests conectados al código real**: `Tests/VideoConcatTests.csproj` (C# con cobertura de helpers, `ResolveContinuationModel`, grafos de audio/vídeo, `ReplaceH3KeyframesWithGuide`, `ResolveContinuationRefine` y `CaptionModels.List()`) y `comfy_node/tests/test_video_concat_nodes.py` (Python con pruebas CUDA, HTTP mock, `IS_CHANGED`, `only_if_dynamic` y `VideoFastSave`).

### Auto Caption (v2.3.0)

- Florence 2 eliminado (ya no se usa `Florence2ModelLoader` / `FL2MODEL`).
- `CaptionModels.cs` rellena el selector consultando Ollama (`http://127.0.0.1:11434/api/tags`, filtra por `capabilities` con `vision`)
  y llama.cpp server (`http://127.0.0.1:8080/v1/models`, en modo router solo modelos lanzados con `--mmproj`).
  Caché de 30 s y timeout de 2 s por servidor: un servidor apagado no bloquea la UI.
- Nodo `VideoAutoCaption` (inputs `backend`, `server_url`, `model`, `instruction`, `max_tokens`):
  - Descarga los modelos de ComfyUI antes de llamar al servidor (comparten GPU).
  - Envía el último frame como PNG (máx. 768 px) por HTTP: Ollama `/api/chat`, llama.cpp `/v1/chat/completions`.
  - Desactiva thinking y limpia bloques `<think>`; tras responder libera la VRAM del LLM
    (`keep_alive: 0` en Ollama, `/models/unload` en llama.cpp router).
  - Si el servidor falla, usa solo el prompt de la sección (la generación no se pierde).
- Formato del prompt resultante: `[Caption]. [Prompt de la sección]`.
- Solo funciona con modelos que usan `LTXVConditioning`. Con los demás (H3, Wan) da error en vez de ignorarse sin avisar.

## Commits

1. `accbbcc1` - Fix audio crossfade: use proper overlap blending like video
2. `58f7cfd` - Implement proper audio handling
3. `8479f05` - Remove redundant Toggleable
4. `3141983` - Fix toggle and prompt logic
5. `ec46789` - Major improvements: crossfade transitions, configurable modes, audio fade
6. `3272147` - feat: add optional RTX Video Super Resolution upscaling
7. `3272147` - feat: add optional RTX Video Super Resolution upscaling
8. `c3b7c3d` - feat/fix: VideoFastSave NVENC, color tags, BT.709, VideoCacheCleanup & LTXV2 audio duration
9. `81bc5cf` - feat: replace Florence 2 auto caption with Ollama / llama.cpp vision models and model selector
10. `ea95bed` - feat: add H3 Guide Frames for MiniMax H3 continuations
11. `613eea9` - Actualizar VideoConcatenator, STATE y tests

## Bug Fixes

### LTXV2 Audio Duration Bug (v2.2.1)

**Problema:** Al establecer duraciones distintas a los clips (ej: 161 frames el original y 241 el de la extensión),
solo se genera audio para 161 frames de los 241 del clip generado por la extensión.

**Causa raíz:** Cuando se genera una sección de continuación con `CreateImageToVideo`, el `CurrentMedia.AttachedAudio`
se hereda del video anterior (inputForSection). En `EnsureHasAudioIfNeeded`, si `AttachedAudio` ya existe,
se retorna sin cambios, NO creando un nuevo `LTXVEmptyLatentAudio` con la duración correcta.
Como resultado, el audio de la sección anterior (161 frames) se usa para la nueva sección (241 frames).

**Solución:**
- Establecer `inputForSection.AttachedAudio = null` antes de llamar a `CreateImageToVideo`
- Esto fuerza a `EnsureHasAudioIfNeeded` a crear un nuevo `LTXVEmptyLatentAudio` con `frames_number` correcto
- También establecer `inputForSection.Frames = frames` (duración objetivo) como respaldo
- Usar `_generator.CurrentAudioVae` actualizado al decodificar audio de las secciones (no el capturado antes del loop)

### Transition Frames
- **Wan (2.1/2.2)**: Requiere frames en formato 4n+1 (5, 9, 13, 17...). Se auto-ajusta al valor más cercano.
- **LTXV**: Sin cambios (ya funciona correctamente).
- Ejemplo: Si el usuario entra 12 frames para Wan, se auto-ajusta a 13.

### VideoFastSave: Video gris + duración 0 (v2.2.0)

**Problema:** El video resultante con "Enable Fast Save" salía gris y sin duración.

**Causas raíz:**
1. Usaba `ffmpeg` del sistema (podía no tener codecs o ser incompatible)
2. Faltaba flag `-n` para sobreescribir sin preguntar (causa hangs)
3. NVENC no tenía flags de color space (`-color_range pc -colorspace bt709 -color_primaries bt709 -color_trc bt709`)
4. Usaba `tempfile.NamedTemporaryFile(delete=False)` en vez de `folder_paths` de ComfyUI

**Soluciones:**
- Usa `imageio_ffmpeg.get_ffmpeg_exe()` (mismo ffmpeg que SwarmSaveAnimationWS)
- Añadido flag `-n` para sobreescribir sin prompt
- Añadidas flags de color space para NVENC (full range BT.709)
- Usa `folder_paths.get_save_image_path()` para directorio temporal (como SwarmSaveAnimationWS)
- Fallback automático CPU si NVENC falla

### VideoCacheCleanup: Auto-free VRAM/RAM (v2.2.0)

**Problema:** Las generaciones subsiguientes se enlentecen porque los modelos se quedan en caché en VRAM/RAM.

**Solución:** Nodo ComfyUI `VideoCacheCleanup` que se ejecuta al final del workflow:
- `comfy.model_management.unload_all_models()` — libera todos los modelos de VRAM
- `comfy.model_management.cleanup_models()` — limpia caché de modelos
- `torch.cuda.empty_cache()` + `gc.collect()` — libera memoria GPU y RAM del sistema

Se añade automáticamente al workflow inline antes del guardado final (`True Final Save`, prioridad 100), además de entre secciones (`only_if_dynamic=True`) y antes de `RTXVideoSuperResolution`.

## TODO: Audio generativo para vídeo concatenado

**Estado:** Bug fix implementado (v2.2.1). Las continuaciones LTXV2 ahora generan audio con la duración correcta.

**Mejora futura (prioridad baja):**
- **Primario:** Si el modelo soporta audio (LTXV-2), generar audio nuevo para toda la duración del vídeo concatenado usando el AudioVAE.
  - Esto requiere pasar el vídeo concatenado por un segundo sampling con el modelo LTXV2 para generar audio coherente de principio a fin.
  - Alternativa más simple: usar el audio de la última sección como audio completo (en lugar de crossfade), ya que el audio de cada sección ahora tiene la duración correcta.
- **Fallback:** Si no hay AudioVAE disponible (SVD, Hunyuan sin audio, Cosmos), mantener el crossfade actual.

**Complejidad técnica:**
- Los modelos de vídeo que generan audio (LTXV-2, Wan) lo producen como parte del latent combinado (`LATENT_AUDIOVIDEO`), no separadamente.
- Para generar audio nuevo para el vídeo concatenado, necesitaríamos:
  1. Re-encodear el vídeo concatenado de vuelta a latent (`VAEEncode` del vídeo concatenado)
  2. Crear un `LATENT_AUDIOVIDEO` combinando el vídeo latent con audio vacío (`LTXVEmptyLatentAudio`)
  3. Decodificar solo la parte de audio con `LTXVAudioVAEDecode`
- **PROBLEMA:** `LTXVEmptyLatentAudio` + `LTXVAudioVAEDecode` sin sampling produce silencio, no audio coherente.
- Para obtener audio coherente, necesitaríamos pasar por un KSampler con el modelo LTXV2 completo, lo cual es muy costoso.