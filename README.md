# es.fotos.distribucion

Herramienta de línea de comandos para Windows que organiza las fotos y vídeos del móvil en carpetas
`Año\Mes`, ayuda a encontrar fotos repetidas y hace copias de seguridad verificadas.

Está pensada para un flujo sencillo: las fotos llegan a una carpeta de entrada (por ejemplo con
[LocalSend](https://localsend.org/) o por USB), el programa las reparte por fecha en la carpeta de fotos
y, de forma periódica, se hace un backup de esa carpeta en otro disco.

Principio general: **el programa nunca borra nada**. Copia, verifica con SHA-256 y, cuando algo sobra,
lo aparta a una carpeta para que decidas tú.

## Funciones

| Modo | Qué hace |
|---|---|
| *(por defecto)* | Copia fotos y vídeos de origen a `destino\Año\Mes` según la fecha real de la foto. |
| `--duplicados` | Busca fotos que se parecen visualmente y genera un informe HTML con miniaturas. |
| `--apartar` | Mueve a `_Apartadas` las fotos elegidas en el informe de duplicados. |
| `--backup` | Copia de seguridad incremental, con versiones y sin borrar nunca. |
| `--verificar` | Comprueba que ningún fichero del backup se ha estropeado. |

## Requisitos

- Windows 10 u 11.
- Para usarlo: nada; el `.exe` publicado incluye el runtime de .NET.
- Para compilarlo: [.NET 10 SDK](https://dotnet.microsoft.com/download).

## Compilar

```powershell
# Ejecutable único y autónomo en .\publicado
dotnet publish es.fotos.distribucion -c Release -r win-x64 -o publicado
```

## Uso

### Organizar fotos por fecha

```powershell
es.fotos.distribucion.exe --origen E:\localSend --destino E:\Fotos
es.fotos.distribucion.exe --simular          # muestra lo que haría, sin escribir nada
```

Copia cada foto o vídeo a `destino\Año\Mes` (por ejemplo `E:\Fotos\2023\Marzo`).

- **Fecha.** Fotos: EXIF (`DateTimeOriginal`), si no la fecha del nombre (`IMG_20230916_...`,
  `IMG-20220608-WA0007`...), si no la fecha de modificación. Vídeos: nombre, metadatos del vídeo,
  fecha de modificación. La fecha de creación del fichero no se usa: al transferirlo pasa a ser la de la copia.
- **Duplicados exactos.** Si el contenido ya está en destino (aunque con otro nombre), no se copia.
- **Mismo nombre, distinto contenido.** Se copia como `nombre (1).jpg`.
- **Verificación.** Cada copia se compara por SHA-256 con el original. El origen nunca se modifica.
- Formatos: `.jpg .jpeg .png .heic .heif .webp .gif .dng .mp4 .mov .3gp .m4v`.

Cada ejecución deja un `distribucion-<fecha>.csv` en la carpeta desde la que se lanza.

### Buscar fotos repetidas

```powershell
es.fotos.distribucion.exe --duplicados --destino E:\Fotos
es.fotos.distribucion.exe --apartar lista.txt --destino E:\Fotos
```

`--duplicados` encuentra fotos que son la misma imagen aunque sean ficheros distintos (reenvíos de
WhatsApp recomprimidos, foto original más copia compartida, ráfagas) y genera un informe HTML con
miniaturas. En el informe se marcan las que sobran y se descarga la lista; `--apartar` las mueve a
`E:\Fotos\_Apartadas`, manteniendo su carpeta. No se borra nada.

### Copia de seguridad

```powershell
es.fotos.distribucion.exe --backup G:\Backup\Fotos
es.fotos.distribucion.exe --backup G:\Backup\Fotos --carpeta E:\Fotos --carpeta "E:\Otra carpeta"
```

Sin `--carpeta` copia `E:\FOTOS` y `E:\Fotos Boda`. Estructura del backup:

```
G:\Backup\Fotos\
├── FOTOS\                       copia de E:\FOTOS (misma estructura)
├── Fotos Boda\                  copia de E:\Fotos Boda
├── _Versiones\<fecha>\...       versión anterior de los ficheros que cambiaron en el original
├── _Eliminados\<fecha>\...      ficheros que ya no están en el original
├── _Registros\*.csv             registro de cada backup y verificación
└── _manifiesto.tsv              ruta, tamaño, fecha y SHA-256 de cada fichero
```

- **Incremental.** Solo copia lo nuevo o lo cambiado; lo que tiene el mismo tamaño y fecha que la última
  vez ni se lee, así que las ejecuciones siguientes tardan segundos.
- **Verificado.** Cada copia se compara por SHA-256 con el original antes de darla por buena.
- **Nunca borra.** Si borras una foto del original, en el backup pasa a `_Eliminados`. Si cambia, la versión
  anterior se guarda en `_Versiones`. Un borrado accidental o un ransomware no destruyen el backup.
- **Freno de seguridad.** Si desaparecen de golpe más de 50 ficheros y más del 10 % del backup
  (disco mal montado, borrado masivo), se detiene sin tocar nada. Si es intencionado, repite con `--forzar`.
- Si el origen no existe o está vacío, no hace nada.
- Si el backup está en la misma unidad que el origen, avisa: un backup en el mismo disco no protege
  de una avería.
- Dos ejecuciones sobre el mismo backup no se pisan: la segunda espera a que termine la primera.

### Verificar el backup

```powershell
es.fotos.distribucion.exe --verificar G:\Backup\Fotos
```

Vuelve a calcular el hash de todo el backup y lo compara con el manifiesto. Informa de ficheros
`CORRUPTO` (el disco los ha estropeado), `FALTA` y `NO REGISTRADO`. Sirve para detectar la degradación
silenciosa del disco, que el backup normal no ve porque no relee lo que no ha cambiado.
Si aparece un fichero corrupto, se restaura copiándolo desde el original.

### Códigos de salida

| Código | Significado |
|---|---|
| 0 | Todo correcto |
| 1 | Algún error (o, en `--verificar`, algún fichero con problemas) |
| 2 | Argumentos no válidos |
| 3 | Backup detenido por demasiados ficheros desaparecidos |

## Programar el backup

Backup semanal (domingos 21:00) y verificación mensual (día 1, 22:00), desde PowerShell:

```powershell
$exe = 'C:\ruta\a\es.fotos.distribucion.exe'
$backup = 'G:\Backup\Fotos'

schtasks /Create /TN "Fotos\Backup semanal" /SC WEEKLY /D SUN /ST 21:00 /TR "`"$exe`" --backup $backup" /F
schtasks /Create /TN "Fotos\Verificacion mensual" /SC MONTHLY /D 1 /ST 22:00 /TR "`"$exe`" --verificar $backup" /F

# Si el PC estaba apagado a esa hora, que se ejecuten al encenderlo
foreach ($t in 'Backup semanal', 'Verificacion mensual') {
    $s = (Get-ScheduledTask -TaskPath '\Fotos\' -TaskName $t).Settings
    $s.StartWhenAvailable = $true
    Set-ScheduledTask -TaskPath '\Fotos\' -TaskName $t -Settings $s | Out-Null
}
```

Comprobarlas:

```powershell
schtasks /Run /TN "Fotos\Backup semanal"                       # lanzarla ahora
Get-ScheduledTaskInfo -TaskPath '\Fotos\' -TaskName 'Backup semanal'   # LastTaskResult: 0 = bien
```

Revisa de vez en cuando `LastTaskResult` y los ficheros de `_Registros`: un backup que falla sin que
nadie lo mire no sirve de nada.

## Recomendaciones

- **Regla 3-2-1**: tres copias, en dos soportes distintos, una fuera de casa. Este programa cubre la
  copia local en otro disco; para la copia externa se puede usar una herramienta como
  [restic](https://restic.net/) o [Kopia](https://kopia.io/) hacia la nube, o un disco guardado en otro sitio.
- **Prueba a restaurar**: de vez en cuando, abre unas cuantas fotos del backup.
- **Limpieza**: `_Eliminados` y `_Versiones` no se vacían solas. Cuando estés seguro, bórralas a mano.
