# Silksong Coop Fixes

Plugin de BepInEx 5 que corrige y mejora el mod **True Local Co-op** (SilksongCoop 0.1.1, de Nexus, código cerrado)
para *Hollow Knight: Silksong* (GOG 1.0.30000). No reemplaza al mod: lo parchea con Harmony.

![Co-op con el HUD de P2](docs/coop-0.2.1.jpg)

## Qué hace
- **Cámara:** mira hacia adelante y hacia abajo según hacia dónde vas; se descongela si queda pegada; trae a P2 si queda fuera de la pantalla (salvo si una jugadora pidió la cámara con L3+R3).
- **HUD de P2 igual al de P1:** máscaras, brillo de los hilos con seda para atar, marco del blasón, carrete de seda con hilos animados, herramientas con su anillo de usos y habilidades.
- **Equipo de P2:** se guarda al salir del juego.
- **Golpes:** van a la jugadora que corresponde, también el vapor, la niebla y otros golpes "directos" del juego.
- **Engranajes:** P2 ya no queda pegada sin control al tocarlos.
- **Látigos y golpes de varios impactos:** la herida va a quien toca el golpe; si toca a las dos, las dos reciben daño y el enemigo sigue con su objetivo.
- **Gusanos de arena:** agarran a la jugadora que está en la arena.
- **Peligros:** pisadas seguras para reaparecer (nunca dentro del terreno ni sobre púas); P2 revive a P1 en un banco y se sienta con el mismo botón.
- **Túneles:** si una jugadora está dentro de un túnel y la otra fuera, se ven las dos (sin cortina negra ni recuadro).
- **Mandos:** P2 recupera su mando apretando un botón si se apagó.
- **Agua y planeo:** vigilantes para no quedar trabadas.
- **Bestia Campana:** las dos montadas durante el viaje.
- **Compatibilidad con la actualización del juego del 12-dic-2026:** reaplica los parches de True Local Co-op que la actualización rompió (agua de P2, daño y muerte de P2, muerte de P1 caída) y evita sus errores rojos al arrancar.

## Requisitos para compilar
- .NET SDK 8 (en la Steam Deck está en `~/.dotnet`, instalado con `dotnet-install.sh`).
- El juego instalado con BepInEx 5 y el mod SilksongCoop. El proyecto referencia los DLL del juego, que no van en el repositorio.

## Compilar e instalar
```bash
./build.sh                       # usa el juego en /run/media/deck/SPCC/Hollow Knight Silksong
GAME="/otra/ruta/al/juego" ./build.sh
```
El DLL queda en `BepInEx/plugins/SilksongCoopFixes/SilksongCoopCamera.dll`. El juego lo carga solo al arrancar:
cerrarlo por completo y volver a abrirlo (volver al menú no basta).

## Configuración
`BepInEx/config/silksongcoop.camera.lookahead.cfg` (cámara, mandos, peligros, golpes).

## Depurar
Todo queda en `BepInEx/LogOutput.log` con etiquetas: `[Hit]`, `[Worm]`, `[Rescue]`, `[Hazard fix]`, `[Water fix]`,
`[Float fix]`, `[HUD spool]`, `[Pad claim]`, `[Bell ride]`.

## Notas
- `decomp/` (código descompilado del juego y del mod) queda fuera del repositorio: no es nuestro.
  Se regenera con `ilspycmd` 8.2.0.7535 (`DOTNET_ROLL_FORWARD=Major`).
