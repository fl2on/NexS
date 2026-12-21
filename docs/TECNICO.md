# NexS por dentro

Notas para quien quiera compilar NexS o entender cómo funciona. Para usarlo, basta con el [README](../README.md).

## Diseño y alcance

El cliente de Windows verifica que el certificado TLS coincida con la huella del código antes de enviar el secreto temporal. Android mantiene la clave del certificado en Android Keystore y escucha solo en la IPv4 seleccionada. El proxy de Windows escucha en loopback. Por cable, NexS habla ADB con un cliente propio (`Adb.cs`), sin instalar las herramientas de Android. No requiere una cuenta, un servidor de coordinación ni ejecutables de las herramientas usadas como referencia.

El tráfico entre Windows y Android está protegido por TLS. A partir del teléfono se conserva la protección que utilice cada aplicación, por ejemplo HTTPS. El proxy de aplicaciones transporta TCP. El modo sistema configura rutas temporales y transporta también datagramas UDP.

## Balanceo opcional de Android

Activa **Sumar Wi-Fi y datos** en la app del móvil. Esta opción puede consumir datos móviles y batería. Con la opción desactivada se usa la ruta predeterminada de Android, que también puede ser móvil.

Cada nueva conexión elige una red validada según sus conexiones activas y la capacidad estimada por Android, con una diferencia máxima de peso de 2 a 1. El teléfono resuelve el nombre y abre el socket en la misma red. Si la conexión inicial falla por falta de ruta o tiempo agotado, NexS reduce la prioridad de esa red durante 12 segundos y puede probar la otra. Una conexión ya establecida conserva su salida hasta cerrarse.

Cuando la red predeterminada aparece como VPN o no se puede identificar, NexS deja que Android elija la ruta para las conexiones nuevas. El indicador muestra las sesiones de las redes seleccionadas explícitamente. La disponibilidad simultánea de ambas depende del teléfono y del operador. Para comprobar el reparto, inicia varias transferencias TCP independientes desde una aplicación configurada con el proxy y observa el contador en Android. La prueba local de 1 MiB solo mide el trayecto hasta el teléfono.

### Referencias de arquitectura

- [NetBird](https://github.com/netbirdio/netbird) y [Headscale](https://github.com/juanfont/headscale) sirvieron para estudiar la separación entre identidad de dispositivo, coordinación y transporte. El enlace de NexS usa emparejamiento local y no necesita plano de control.
- [OpenZiti](https://github.com/openziti/ziti) y [Octelium](https://github.com/octelium/octelium) sirvieron como referencias para delimitar acceso y alcance. NexS acota su proxy a las aplicaciones configuradas y autentica las sesiones en Android.
- [frp](https://github.com/fatedier/frp) sirvió de referencia para separar el puerto de entrada del transporte. NexS mantiene el puerto de la PC en loopback y termina el enlace TLS en el teléfono.

## Compilación

En Windows, con el SDK de .NET 10:

```powershell
dotnet publish -c Release --no-self-contained -o dist
```

Modo de todo el sistema (adaptador NexS, wintun):

```powershell
cd tun; go build -ldflags "-s -w -H windowsgui" -o ../dist/nexs-tun.exe .; ./fetch-wintun.ps1 -OutDir ../dist
```

`nexs-tun.exe` crea el adaptador NexS, termina cada conexión TCP en una pila propia (gVisor) y la reabre por el enlace. Lleva UDP (juegos, llamadas, QUIC) por el mismo enlace, responde el DNS con el resolvedor más rápido y prioriza el tráfico en tiempo real frente a las descargas. Sus rutas existen solo mientras el enlace está activo. Diseño adaptado de net-merge (MIT).

Para Android, usa PowerShell 7 y ejecuta `./android/build.ps1`. El script usa el JDK y el SDK de Android instalados, con plataforma y Build-Tools 35.0.0. Publica el APK firmado en `dist`.

## Bloqueo de anuncios

`dist/blocklist.txt` es la lista unificada de [StevenBlack/hosts](https://github.com/StevenBlack/hosts) (MIT). El DNS de NexS responde 0.0.0.0 a esos dominios y a sus subdominios. Para desactivar el bloqueo, borra el archivo y reinicia el servicio NexS.

`dist/phishing.txt` es la lista de [Phishing Army](https://phishing.army/) (gratis para uso personal). Esos dominios llevan a una página «Bloqueado por NexS» y la PC muestra un aviso.

### Perfil móvil opcional del adaptador NexS

En PowerShell, desde la carpeta del proyecto, usa `./tools/PerfilMovil.ps1 Activar` o `./tools/PerfilMovil.ps1 Desactivar`. Los cambios en `%ProgramData%\NexS\mobile.json` se aplican al iniciar el servicio. Añade `-ReiniciarServicio` para aplicarlos en el momento. El script rechaza el reinicio si aún hay rutas activas de NexS. Puede requerir permisos de administrador.

El perfil solo actúa sobre paquetes que pasan por Wintun en modo sistema. Normaliza el TTL IPv4 a 65 y descarta IPv6 en ambos sentidos. La MTU predeterminada de 1420 determina el MSS anunciado por la pila TCP local. Usa `-MTU 1400` para ajustarla al enlace (1280 a 1500). Android abre conexiones independientes con sus propios valores. El perfil no detecta la MTU del teléfono.

NexS procesa DNS por TCP y UDP en el puerto 53 y envía las consultas externas a sus resolvedores por el enlace del teléfono. Las rutas de otros adaptadores, el proxy fuera de Wintun y el DNS cifrado de las aplicaciones quedan fuera del filtro. El perfil no garantiza que todo el equipo esté libre de fugas.

`-Mbps 10` limita a 10 Mbps por sentido, con pequeñas ráfagas. El valor 0 predeterminado deja la velocidad libre. El parámetro opcional `-PausarActualizaciones` rechaza consultas a dominios conocidos de actualización de Windows, Apple y Ubuntu. Puede retrasar parches de seguridad. No detiene servicios ni cubre destinos en caché u otros servidores. Vuelve a ejecutar Activar sin ese parámetro para retirar el filtro.

### DNS y bibliotecas locales

El adaptador prioriza el servidor con mejor tiempo para cada sitio. Si aún no hay respuesta, consulta un segundo servidor a los 45 ms y después añade uno cada 100 ms hasta agotar los cinco. Un fallo adelanta el siguiente intento. Las consultas idénticas simultáneas comparten la búsqueda y cada cliente recibe su propio identificador. Los contadores de agrupación y respaldo se reinician con el servicio. Resolver nombres más rápido puede reducir la espera inicial de una página. La velocidad de transferencia sigue dependiendo del enlace.

Para ampliar un catálogo ya generado con Decentraleyes, usa `python -I tools/cdn_aliases.py <carpeta-de-Decentraleyes> dist/cdn obj/map-expanded.tsv`. El importador consulta por HTTPS las direcciones candidatas y compara su contenido con los archivos locales. No ejecuta JavaScript ni cambia el catálogo activo. Revisa el resultado antes de sustituir `dist/cdn/map.tsv`. El servicio lee el catálogo una vez por proceso. Conserva la licencia distribuida junto con las bibliotecas.

### Juegos

En modo sistema, la prioridad de las aplicaciones y los límites de transferencia se aplican por separado en cada sentido. Las transferencias TCP en segundo plano ceden capacidad mientras hay tráfico interactivo. Si las sondas de un servidor muestran un pico durante una transferencia, NexS reduce el presupuesto durante seis segundos. La categoría de Minecraft Java se reconoce por el entorno de ejecución de Minecraft o por Java en el puerto 25565.

El panel Juegos conserva las 30 sondas más recientes por aplicación y servidor activo. La variación usa la diferencia absoluta entre respuestas consecutivas. Una sonda sin respuesta no demuestra pérdida de paquetes de la partida. La estimación puede cambiar si Android usa otra red para las sondas. No se sondean fuera del túnel los destinos enviados por VPN.

Android 0.34 admite UDP por WireGuard para las aplicaciones de PC asignadas a VPN. El cliente anterior rechaza el nuevo comando. La selección automática de red pondera los tiempos de conexión y su variación al abrir un flujo nuevo. Un flujo establecido conserva su salida. USB sigue usando ADB y TLS con entrega ordenada por flujo.
