# Silksong Coop Fixes

Plugin de BepInEx 5 que corrige y mejora el mod **True Local Co-op** (SilksongCoop 0.1.1, de Nexus, código cerrado)
para *Hollow Knight: Silksong* (GOG 1.0.30000). No reemplaza al mod: lo parchea con Harmony.

![Co-op con el HUD de P2](docs/coop-0.2.1.jpg)

![Los dos marcadores en el mapa](docs/coop-map-0.4.3.jpg)

## Qué hace
- **Cámara:** mira hacia adelante y hacia abajo según hacia dónde vas; se descongela si queda pegada; trae a P2 si queda fuera de la pantalla (salvo si una jugadora pidió la cámara con L3+R3).
- **HUD de P2 igual al de P1:** máscaras, brillo de los hilos con seda para atar, marco del blasón, carrete de seda con hilos animados, herramientas con su anillo de usos y habilidades. Las máscaras llenas de P2 tienen cara aunque P1 no tenga ninguna (P1 caída).
- **Memoria y tirones:** el HUD de P2 ya no genera ~300 MB/min de basura administrada (era la causa de los tirones periódicos y del crecimiento de memoria); también se recortó la de Rescue, Map, Float y Wound. Guardia del recolector (`Debug.GcGuard`, encendida): si el recolector del juego se traba, fuerza una colección para que la memoria no crezca en gigas.
- **Equipo de P2:** se guarda al salir del juego.
- **Golpes:** van a la jugadora que corresponde, también el vapor, la niebla y otros golpes "directos" del juego.
- **Engranajes:** P2 ya no queda pegada sin control al tocarlos; los engranajes móviles que quedaban quietos tras golpear a P2 vuelven a moverse.
- **Látigos y golpes de varios impactos:** la herida va a quien toca el golpe; si toca a las dos, las dos reciben daño y el enemigo sigue con su objetivo.
- **Gusanos de arena:** cada jugadora tiene su propio agarre (copia del dañador para P2), así que el gusano agarra a quien lo tocó y puede agarrar a las dos a la vez (`Combat.WormDamagerForP2`). La cámara se queda con P1 mientras P2 está fuera de juego.
- **Sin tirones cuando P2 cae:** se saltan las pausas de impacto mientras P2 cae en un peligro (`Camera.NoHitStopWhenP2Falls`) y el capullo se dibuja directo, sin copiar y desarmar el prefab del juego en cada muerte (`Fixes.CocoonWithoutPrefabCopy`).
- **Ascensores de jaula:** esperan unos segundos a la otra jugadora, entre quien entre primero, y luego parten con quien esté dentro (`Fixes.CageLiftWaitSeconds`).
- **Peligros:** pisadas seguras para reaparecer (nunca dentro del terreno ni sobre púas); P2 revive a P1 en un banco y se sienta con el mismo botón.
- **Túneles:** si una jugadora está dentro de un túnel y la otra fuera, se ven las dos (sin cortina negra ni recuadro).
- **Zonas enmascaradas:** con una jugadora dentro y otra fuera, la máscara inversa de la zona ya no tapa a la de fuera (`Fixes.InverseMaskFix`).
- **Oscuridad de P1:** se destraba la viñeta de P1 cuando queda en su estado de muerte por peligro y la pantalla queda casi negra fuera de las zonas oscuras (`Fixes.VignetteFix`; sin confirmar en juego).
- **Mandos:** P2 recupera su mando apretando un botón si se apagó; el orden lo decide Steam Input; el plugin solo re-aprende el mando de P1 si otro lo mueve más de un minuto mientras el suyo está callado.
- **Entregas de los mensajeros (opcional, apagado):** `Comfort.DeliveriesDontBreak` hace que el encargo no se dañe por golpes ni por tiempo.
- **Agua y planeo:** vigilantes para no quedar trabadas.
- **Bestia Campana:** las dos montadas durante el viaje; P2 puede pedirlo aunque P1 esté lejos (`Fixes.BellBeastSeesP2`).
- **Agarres que matan y salas de recuerdo:** si un enemigo agarra a P1 (ladrones de rosarios) ya no arrastra a P2, y si P1 muere ahí va al capullo en vez de morir las dos (`Fixes.EnemyGrabIsNoCutscene`, `Fixes.CocoonInMemoryRooms`).
- **Aguas con gusanos:** cada jugadora gasta su propio amuleto; el HUD de P2 muestra su corona, su nido y su seda carcomida. Nadar quieta más de 20 s ya no la suelta.
- **Banco con Eva:** la seda de P2 se llena poco a poco como la de P1 (`Fixes.P2BenchSilkWithEva`).
- **Regreso tras un peligro:** dentro de la arena si las compuertas están cerradas; con P1 en el capullo, solo a suelo que siga ahí y lejos de los bordes.
- **Viaje en la Bestia Campana:** P2 sale en el video del viaje, sentada detrás de P1 y tocando el Needolin, con sus colores (`Fixes.BellRideShowsP2`; melodía: `Fixes.BellRideMelody`). Usa los sprites y el sonido que el juego ya tiene cargados.
- **Compuertas de jefes:** si una cae primero al foso, la otra llega con ella antes de quedar encerrada fuera (`Fixes.GateLockout`).
- **Agarres (Swamp Barnacle):** el agarre es de quien tocó la lengua, que se suelta con su propio mando (`Fixes.GrabBelongsToToucher`).
- **Ascensores con palanca:** salen al instante y no se devuelven por un segundo golpe casi simultáneo ni por la placa de llamada.
- **Puertas con P1 caído:** P2 puede entrar por las puertas de apretar Arriba (`Fixes.DoorsWhileP1Down`).
- **Brújula por jugadora:** el mapa marca a quien la lleve, P1 en rojizo suave y P2 en azul pálido (`Fixes.CompassPerPlayer`, colores en `HUD.MapMarkerP1/P2`).
- **Diálogos:** P2 también puede pasar los que arrancan solos y elegir Sí/No (`Controllers.P2PassesAnyDialogue`; sin confirmar en juego).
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
`BepInEx/config/silksongcoop.camera.lookahead.cfg` (cámara, mandos, peligros, golpes, arreglos).

## Depurar
Todo queda en `BepInEx/LogOutput.log` con etiquetas: `[Hit]`, `[Worm]`, `[Rescue]`, `[Hazard fix]`, `[Water fix]`,
`[Float fix]`, `[HUD spool]`, `[Pad claim]`, `[Bell ride]`.

Diagnósticos extra en la sección `[Debug]` del .cfg, apagados por defecto: `MemoryLog` (`[Mem]`, `[Alloc]`), `DarkLog`
(`[Dark diag]`), `VignetteLog` (viñeta de P1), `MapLog` (`[Map diag]`, `[Map fix]`), `HeroPhysicsTrace` (`[Trace]`) y `HitchLog`
(`[Hit-stop]`, tiempo de armado del capullo). Apagados no parchean ni miden nada. `TestBot`/`TestBotKey` (bot de prueba
para P2) también vienen apagados.

## Notas
- `decomp/` (código descompilado del juego y del mod) queda fuera del repositorio: no es nuestro.
  Se regenera con `ilspycmd` 8.2.0.7535 (`DOTNET_ROLL_FORWARD=Major`).
