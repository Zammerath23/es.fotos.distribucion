using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using MetadataExtractor;
using MetadataExtractor.Formats.Exif;
using MetadataExtractor.Formats.QuickTime;
using Directory = System.IO.Directory;

namespace es.fotos.distribucion;

/// <summary>
/// Copia fotos y vídeos de un directorio origen a destino\Año\Mes, usando la fecha real de la foto.
///
/// Uso: es.fotos.distribucion [--origen E:\localSend] [--destino E:\Fotos] [--simular]
///
/// - Fecha de la foto, por orden de fiabilidad:
///     imágenes: EXIF (DateTimeOriginal) → fecha en el nombre → fecha de modificación
///     vídeos:   fecha en el nombre → metadatos del vídeo → fecha de modificación
///   La fecha de creación del fichero NO se usa: al transferir (LocalSend, USB...) pasa a ser la de la copia.
/// - Duplicados por contenido (SHA-256): si la foto ya está en destino, aunque tenga otro nombre, no se copia.
/// - Si existe un fichero con el mismo nombre pero distinto contenido, se copia como "nombre (1).jpg".
/// - Cada copia se verifica comparando el hash con el original. El origen nunca se modifica.
/// - --simular no escribe nada en destino; solo muestra y registra lo que haría.
/// </summary>
internal static class Program
{
    private static readonly HashSet<string> ExtensionesImagen = new(StringComparer.OrdinalIgnoreCase)
        { ".jpg", ".jpeg", ".png", ".heic", ".heif", ".webp", ".gif", ".dng" };

    private static readonly HashSet<string> ExtensionesVideo = new(StringComparer.OrdinalIgnoreCase)
        { ".mp4", ".mov", ".3gp", ".m4v" };

    private const string ExtensionParcial = ".parcial";

    private const string Ayuda = """
        es.fotos.distribucion — organiza fotos y vídeos en carpetas Año\Mes

        USO
          es.fotos.distribucion.exe [--origen <dir>] [--destino <dir>] [--simular]
              Copia las fotos de origen a destino\Año\Mes (p.ej. E:\Fotos\2023\Marzo).
              Por defecto: origen E:\localSend, destino E:\Fotos.
              --simular   No escribe nada; solo muestra y registra lo que haría.

          es.fotos.distribucion.exe --duplicados [--destino <dir>]
              Busca fotos que se parecen visualmente (reenvíos de WhatsApp, copias recomprimidas,
              ráfagas...) y genera un informe HTML con miniaturas para revisarlas. No modifica nada.

          es.fotos.distribucion.exe --apartar <lista.txt> [--destino <dir>]
              Mueve las fotos de la lista (descargada desde el informe) a destino\_Apartadas,
              manteniendo su carpeta. No borra nada.

          es.fotos.distribucion.exe --backup <dir> [--carpeta <dir>]... [--forzar]
              Copia de seguridad incremental en <dir> (p.ej. G:\Backup\Fotos).
              Por defecto copia E:\FOTOS y E:\Fotos Boda; con --carpeta se eligen otras.
              Solo copia lo nuevo o cambiado y verifica cada copia con SHA-256. No borra nunca:
              lo eliminado del original va a _Eliminados\fecha y lo sobrescrito a _Versiones\fecha.
              Si desaparecen muchos ficheros de golpe, se detiene sin tocar nada (salvo --forzar).

          es.fotos.distribucion.exe --verificar <dir>
              Vuelve a calcular el hash de todo el backup y avisa de ficheros corruptos o que faltan.

          es.fotos.distribucion.exe --ayuda
              Muestra esta ayuda.

        CÓMO DECIDE
          Fecha:  fotos → EXIF, si no nombre del fichero (IMG_20230916_...), si no fecha de modificación.
                  vídeos → nombre, si no metadatos del vídeo, si no fecha de modificación.
          Duplicados exactos (mismo contenido, aunque cambie el nombre) no se copian.
          Mismo nombre con distinto contenido → se copia como "nombre (1).jpg".
          Cada copia se verifica contra el original. El origen nunca se modifica.
          Ignora ficheros ocultos/temporales (.temp-...) y extensiones que no son foto o vídeo.

        REGISTRO
          Cada ejecución deja un .csv (o .html con --duplicados) en la carpeta desde la que se lanza.
          --backup y --verificar lo dejan en <dir>\_Registros.
          Código de salida: 0 bien, 1 error, 3 backup detenido por demasiados ficheros desaparecidos.
        """;

    private static readonly CultureInfo Espanol = new("es-ES");

    // 20230916, 2023-09-16, 2023_09_16 dentro del nombre (IMG_20230916_165627, IMG-20220608-WA0007,
    // "Imagen de WhatsApp 2025-08-20 a las ...").
    private static readonly Regex FechaEnNombre = new(@"(?<!\d)((?:19|20)\d{2})[-_]?(\d{2})[-_]?(\d{2})(?!\d{3})",
        RegexOptions.Compiled);

    private static int Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        var origen = @"E:\localSend";
        var destino = @"E:\Fotos";
        var simular = false;
        var duplicados = false;
        string? listaApartar = null;
        string? dirBackup = null;
        string? dirVerificar = null;
        var carpetasBackup = new List<string>();
        var forzar = false;

        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i].ToLowerInvariant())
            {
                case "--origen" when i + 1 < args.Length: origen = args[++i]; break;
                case "--destino" when i + 1 < args.Length: destino = args[++i]; break;
                case "--simular": simular = true; break;
                case "--duplicados": duplicados = true; break;
                case "--apartar" when i + 1 < args.Length: listaApartar = args[++i]; break;
                case "--backup" when i + 1 < args.Length: dirBackup = args[++i]; break;
                case "--verificar" when i + 1 < args.Length: dirVerificar = args[++i]; break;
                case "--carpeta" when i + 1 < args.Length: carpetasBackup.Add(args[++i]); break;
                case "--forzar": forzar = true; break;
                case "-h" or "--help" or "--ayuda" or "/?":
                    Console.WriteLine(Ayuda);
                    return 0;
                default:
                    Console.Error.WriteLine($"Argumento no reconocido: {args[i]}");
                    Console.Error.WriteLine();
                    Console.Error.WriteLine(Ayuda);
                    return 2;
            }
        }

        if (dirVerificar is not null)
            return Backup.Verificar(dirVerificar);
        if (dirBackup is not null)
        {
            if (carpetasBackup.Count == 0) carpetasBackup.AddRange([@"E:\FOTOS", @"E:\Fotos Boda"]);
            return Backup.Ejecutar(carpetasBackup, dirBackup, forzar);
        }

        if (duplicados || listaApartar is not null)
        {
            if (!OperatingSystem.IsWindows()) { Console.Error.WriteLine("Solo disponible en Windows."); return 1; }
            destino = Path.GetFullPath(destino);
            if (!Directory.Exists(destino)) { Console.Error.WriteLine($"No existe: {destino}"); return 1; }
            return listaApartar is not null
                ? InformeDuplicados.Apartar(destino, listaApartar)
                : InformeDuplicados.Generar(destino);
        }

        if (!Directory.Exists(origen))
        {
            Console.Error.WriteLine($"No existe el directorio origen: {origen}");
            return 1;
        }

        origen = Path.GetFullPath(origen);
        destino = Path.GetFullPath(destino);
        if (destino.StartsWith(origen.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(origen, destino, StringComparison.OrdinalIgnoreCase))
        {
            Console.Error.WriteLine("El destino no puede estar dentro del origen.");
            return 1;
        }

        var rutaLog = Path.Combine(Environment.CurrentDirectory,
            $"distribucion-{DateTime.Now:yyyyMMdd-HHmmss}{(simular ? "-simulacion" : "")}.csv");
        using var log = new StreamWriter(rutaLog, false, new UTF8Encoding(true));
        log.WriteLine("resultado;origen;destino;fecha;fuente_fecha;detalle");

        if (simular) Console.WriteLine("*** MODO SIMULACIÓN: no se escribe nada en destino ***");
        Console.WriteLine($"Origen:  {origen}");
        Console.WriteLine($"Destino: {destino}");
        Console.WriteLine("Indexando destino...");

        var indice = new IndiceDestino(destino);
        var resumen = new Dictionary<string, int>();
        void Contar(string clave) => resumen[clave] = resumen.GetValueOrDefault(clave) + 1;

        var ficheros = Directory.EnumerateFiles(origen, "*", SearchOption.AllDirectories)
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
            .ToList();
        Console.WriteLine($"{ficheros.Count} ficheros en origen.");

        var n = 0;
        foreach (var fichero in ficheros)
        {
            n++;
            if (n % 500 == 0) Console.WriteLine($"  {n}/{ficheros.Count}...");

            try
            {
                var (resultado, rutaDestino, fecha, fuente, detalle) = Procesar(fichero, destino, indice, simular);
                Contar(resultado);
                log.WriteLine(string.Join(";", resultado, Csv(fichero), Csv(rutaDestino ?? ""),
                    fecha?.ToString("yyyy-MM-dd HH:mm:ss") ?? "", fuente ?? "", Csv(detalle ?? "")));
                if (resultado is "ERROR")
                    Console.WriteLine($"  ERROR {fichero}: {detalle}");
            }
            catch (Exception ex)
            {
                Contar("ERROR");
                log.WriteLine($"ERROR;{Csv(fichero)};;;;{Csv(ex.Message)}");
                Console.WriteLine($"  ERROR {fichero}: {ex.Message}");
            }
        }

        Console.WriteLine();
        Console.WriteLine("Resumen:");
        foreach (var (clave, valor) in resumen.OrderBy(r => r.Key))
            Console.WriteLine($"  {clave,-22} {valor,7}");
        Console.WriteLine($"Registro detallado: {rutaLog}");
        return resumen.ContainsKey("ERROR") ? 1 : 0;
    }

    private static (string resultado, string? destino, DateTime? fecha, string? fuente, string? detalle)
        Procesar(string fichero, string dirDestino, IndiceDestino indice, bool simular)
    {
        var info = new FileInfo(fichero);
        var ext = info.Extension;

        if (info.Name.StartsWith('.') || info.Attributes.HasFlag(FileAttributes.Hidden))
            return ("IGNORADO", null, null, null, "fichero oculto o temporal");
        var esVideo = ExtensionesVideo.Contains(ext);
        if (!esVideo && !ExtensionesImagen.Contains(ext))
            return ("IGNORADO", null, null, null, $"extensión no soportada ({ext})");
        if (info.Length == 0)
            return ("IGNORADO", null, null, null, "fichero vacío");

        var (fecha, fuente) = ObtenerFecha(info, esVideo);
        var carpeta = Path.Combine(dirDestino, fecha.Year.ToString(), NombreMes(fecha.Month));

        var hash = Hash(fichero);
        var existente = indice.BuscarDuplicado(info.Length, hash);
        if (existente is not null)
            return ("DUPLICADO", existente, fecha, fuente, "ya existe en destino con el mismo contenido");

        var rutaDestino = RutaLibre(carpeta, info.Name, indice);
        var resultado = "COPIADO";

        if (!simular)
        {
            Directory.CreateDirectory(carpeta);
            var temporal = rutaDestino + ExtensionParcial;
            File.Copy(fichero, temporal, overwrite: true);
            if (Hash(temporal) != hash)
            {
                File.Delete(temporal);
                return ("ERROR", rutaDestino, fecha, fuente, "la copia no coincide con el original");
            }
            File.Move(temporal, rutaDestino);
            File.SetLastWriteTime(rutaDestino, info.LastWriteTime);
            File.SetCreationTime(rutaDestino, fecha);
        }
        else
        {
            resultado = "SE COPIARÍA";
        }

        indice.Agregar(rutaDestino, info.Length, hash);
        var detalle = Path.GetFileName(rutaDestino) != info.Name ? "renombrado: ya existía otro fichero con ese nombre" : null;
        return (resultado, rutaDestino, fecha, fuente, detalle);
    }

    private static (DateTime fecha, string fuente) ObtenerFecha(FileInfo info, bool esVideo)
    {
        DateTime? metadatos = null;
        try { metadatos = esVideo ? FechaVideo(info.FullName) : FechaExif(info.FullName); }
        catch { /* metadatos ilegibles: seguimos con el nombre */ }

        var nombre = FechaDelNombre(info.Name);

        if (!esVideo && metadatos is { } exif) return (exif, "EXIF");
        if (nombre is { } fn) return (fn, "nombre");
        if (metadatos is { } mv) return (mv, "metadatos vídeo");
        return (info.LastWriteTime, "fecha modificación");
    }

    private static DateTime? FechaExif(string ruta)
    {
        var dirs = ImageMetadataReader.ReadMetadata(ruta);
        foreach (var dir in dirs.OfType<ExifSubIfdDirectory>())
        {
            if (dir.TryGetDateTime(ExifDirectoryBase.TagDateTimeOriginal, out var d) && Valida(d)) return d;
            if (dir.TryGetDateTime(ExifDirectoryBase.TagDateTimeDigitized, out d) && Valida(d)) return d;
        }
        return null;
    }

    private static DateTime? FechaVideo(string ruta)
    {
        var dirs = ImageMetadataReader.ReadMetadata(ruta);
        foreach (var dir in dirs.OfType<QuickTimeMovieHeaderDirectory>())
        {
            // QuickTime guarda la fecha en UTC.
            if (dir.TryGetDateTime(QuickTimeMovieHeaderDirectory.TagCreated, out var d))
            {
                var local = DateTime.SpecifyKind(d, DateTimeKind.Utc).ToLocalTime();
                if (Valida(local)) return local;
            }
        }
        return null;
    }

    private static DateTime? FechaDelNombre(string nombre)
    {
        foreach (Match m in FechaEnNombre.Matches(nombre))
        {
            if (DateTime.TryParseExact($"{m.Groups[1].Value}{m.Groups[2].Value}{m.Groups[3].Value}", "yyyyMMdd",
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) && Valida(d))
                return d;
        }
        return null;
    }

    private static bool Valida(DateTime d) => d.Year >= 1990 && d <= DateTime.Now.AddDays(1);

    private static string NombreMes(int mes) =>
        Espanol.TextInfo.ToTitleCase(Espanol.DateTimeFormat.GetMonthName(mes));

    private static string RutaLibre(string carpeta, string nombre, IndiceDestino indice)
    {
        var ruta = Path.Combine(carpeta, nombre);
        var baseNombre = Path.GetFileNameWithoutExtension(nombre);
        var ext = Path.GetExtension(nombre);
        for (var i = 1; File.Exists(ruta) || indice.Contiene(ruta); i++)
            ruta = Path.Combine(carpeta, $"{baseNombre} ({i}){ext}");
        return ruta;
    }

    internal static string Hash(string ruta)
    {
        using var stream = new FileStream(ruta, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private static string Csv(string s) => s.Contains(';') || s.Contains('"') ? $"\"{s.Replace("\"", "\"\"")}\"" : s;

    /// <summary>
    /// Índice de lo que ya hay en destino. Se agrupa por tamaño y solo se calcula el hash de los ficheros
    /// cuyo tamaño coincide con el de alguno del origen, para no leer todo el destino.
    /// </summary>
    private sealed class IndiceDestino
    {
        private sealed class Entrada(string ruta, string? hash)
        {
            public string Ruta { get; } = ruta;
            public string? Hash { get; set; } = hash;
        }

        private readonly Dictionary<long, List<Entrada>> _porTamano = new();
        private readonly HashSet<string> _rutas = new(StringComparer.OrdinalIgnoreCase);

        public IndiceDestino(string destino)
        {
            if (!Directory.Exists(destino)) return;
            foreach (var f in Directory.EnumerateFiles(destino, "*", SearchOption.AllDirectories))
            {
                if (f.EndsWith(ExtensionParcial, StringComparison.OrdinalIgnoreCase)) continue;
                Agregar(f, new FileInfo(f).Length, null);
            }
        }

        public void Agregar(string ruta, long tamano, string? hash)
        {
            if (!_porTamano.TryGetValue(tamano, out var lista))
                _porTamano[tamano] = lista = new List<Entrada>();
            lista.Add(new Entrada(ruta, hash));
            _rutas.Add(ruta);
        }

        public bool Contiene(string ruta) => _rutas.Contains(ruta);

        public string? BuscarDuplicado(long tamano, string hash)
        {
            if (!_porTamano.TryGetValue(tamano, out var lista)) return null;
            foreach (var e in lista)
            {
                e.Hash ??= Program.Hash(e.Ruta);
                if (e.Hash == hash) return e.Ruta;
            }
            return null;
        }
    }
}
