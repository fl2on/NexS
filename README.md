<h1><img src="docs/img/icono.png" width="44" align="top" alt=""> NexS</h1>

<p><b>Pasa el internet de tu móvil Android a tu PC con Windows, por USB o por Wi-Fi.</b><br>
Si la PC ya tiene internet, usa las dos conexiones a la vez. No necesita root ni cuenta.</p>

<img src="docs/img/nexs.png" width="1000" alt="NexS conectado por USB: la app en el móvil y la ventana en la PC">

<sub>Las cifras y los nombres de las imágenes son de ejemplo.</sub>

## Qué hace

### Suma dos conexiones

<img src="docs/img/sumar.png" width="440" align="right" alt="Interruptor «Usar también el internet de la PC», encendido">

Reparte lo que abres entre el internet de la PC y el del móvil. Si uno se cae, lo nuevo sale por el otro.

En el móvil también puedes sumar el Wi-Fi y los datos.

<br clear="all">

### Los juegos van primero

<img src="docs/img/juegos.png" width="440" align="right" alt="Página Juegos: una partida de Minecraft con el tiempo de respuesta y su variación">

Las descargas ceden el paso mientras juegas o hablas. La página **Juegos** muestra cuánto tarda en responder el servidor de tu partida.

<br clear="all">

### Controla los datos

<img src="docs/img/datos.png" width="440" align="right" alt="Página Datos: consumo del mes y apps que más gastan">

Muestra cuánto llevas este mes y qué apps gastan más.

Pon un límite y NexS avisa al 80 % y al 100 %. También puede desconectarse al llegar.

<br clear="all">

### Bloquea anuncios y estafas

<img src="docs/img/bloqueos.png" width="440" align="right" alt="Lista de últimos bloqueos: tres rastreadores y una web de estafa">

Funciona en toda la PC, no solo en el navegador, y sigue activo aunque el móvil no esté conectado.

Si bloquea algo que necesitas, puedes permitirlo.

<br clear="all">

### Revisa los archivos

<img src="docs/img/archivo.png" width="440" align="right" alt="Aviso sobre un programa llamado Factura_diciembre.pdf.exe, disfrazado de PDF">

Mira lo que descargas y lo que llega en memorias USB, y te pregunta antes de abrir algo peligroso.

No sustituye al antivirus.

<br clear="all">

### Aclara los enlaces cortos

<img src="docs/img/enlace.png" width="440" align="right" alt="Aviso: enlace real copiado, de bit.ly a youtube.com, sin rastreadores">

Copias un bit.ly y pegas la dirección real, sin rastreadores.

<br clear="all">

Además:

- **Fotos:** al subirlas a Discord, WhatsApp o el navegador, quita la ubicación y los datos de la cámara.
- **Compartir:** el móvil puede crear una Wi-Fi para otros aparatos, con límite para cada uno.
- **VPN:** usa tu configuración de WireGuard solo en las apps y webs que elijas.

## Instalar

<table>
  <tr><th align="left">En la PC</th><td>Windows 10 (2004) o Windows 11</td><td><code>NexS.msi</code></td></tr>
  <tr><th align="left">En el móvil</th><td>Android 8 o posterior</td><td><code>NexS-Android.apk</code></td></tr>
</table>

Instala los dos, conecta el cable USB y toca <kbd>Permitir</kbd> en el móvil. La próxima vez se conecta solo.

Windows avisará de que no reconoce al editor, porque el instalador todavía no está firmado.

<details>
<summary><b>El móvil no pregunta nada</b></summary>

<br>

Activa la depuración USB. Solo hace falta una vez:

1. En <kbd>Ajustes</kbd> › <kbd>Información del teléfono</kbd>, toca siete veces <kbd>Número de compilación</kbd>.
2. En <kbd>Ajustes</kbd> › <kbd>Opciones de desarrollador</kbd>, activa <kbd>Depuración USB</kbd>.
3. Vuelve a conectar el cable.

Si ya estaba activada, prueba otro cable: algunos solo cargan.

</details>

<details>
<summary><b>Conectar sin cable</b></summary>

<br>

**Wi-Fi Direct.** El móvil crea una red solo para tu PC. Conéctalos por cable la primera vez y luego elige <kbd>Wi-Fi Direct</kbd> en el móvil.

**La misma Wi-Fi.** Si los dos están en el Wi-Fi de casa, abre NexS en el móvil y toca el nombre de tu PC.

</details>

## El icono junto al reloj

<table>
  <tr>
    <td align="center" width="120"><img src="docs/img/cara-verde.svg" width="36" alt="Verde"><br>Va rápido</td>
    <td align="center" width="120"><img src="docs/img/cara-amarilla.svg" width="36" alt="Amarillo"><br>Va regular</td>
    <td align="center" width="120"><img src="docs/img/cara-roja.svg" width="36" alt="Rojo"><br>Va lento</td>
    <td align="center" width="120"><img src="docs/img/cara-gris.svg" width="36" alt="Gris"><br>Sin móvil</td>
  </tr>
</table>

Mira hacia abajo cuando descargas y hacia arriba cuando subes.

## Privacidad

NexS no tiene servidores propios. La conexión entre el móvil y la PC va cifrada. Solo consulta a otros servicios para esto:

<table>
  <tr><td>Encontrar la dirección de cada web</td><td>Cloudflare, Google y Quad9</td></tr>
  <tr><td>Test de velocidad</td><td>Cloudflare e ipinfo.io</td></tr>
  <tr><td>Revisar un enlace</td><td>La propia web del enlace</td></tr>
  <tr><td>Segunda opinión sobre archivos y webs</td><td>VirusTotal, solo si añades tu clave. No recibe el archivo, solo su huella</td></tr>
</table>
