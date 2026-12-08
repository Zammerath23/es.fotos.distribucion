using System.Globalization;
using System.Text;

namespace es.fotos.distribucion;

/// <summary>
/// Copia de seguridad incremental de una o varias carpetas a un directorio de backup.
///
/// Estructura del backup:
///   backup\FOTOS\...              copia de E:\FOTOS (misma estructura)
///   backup\Fotos Boda\...         copia de E:\Fotos Boda
///   backup\_Versiones\fecha\...   versión anterior de los ficheros que han cambiado en el original
///   backup\_Eliminados\fecha\...  ficheros que ya no están en el original (nunca se borran)
///   backup\_Registros\*.csv       registro de cada ejecución
///   backup\_manifiesto.tsv        ruta, tamaño, fecha de modificación y SHA-256 de cada fichero
///
/// - Solo copia lo nuevo o lo que ha cambiado (por tamaño + fecha; si difieren, se compara el hash).
/// - Cada copia se verifica con SHA-256 antes de darla por buena.
/// - El backup nunca borra: lo eliminado o sobrescrito se aparta a _Eliminados / _Versiones.
/// - Si van a desaparecer muchos ficheros de golpe (disco mal montado, borrado accidental, ransomware),
///   no hace nada salvo que se pase --forzar.
/// - --verificar vuelve a calcular el hash de todo el backup y lo compara con el manifiesto.
/// </summary>
internal static class Backup
{
    private const string NombreManifiesto = "_manifiesto.tsv";
    private const string CarpetaEliminados = "_Eliminados";
    private const string CarpetaVersiones = "_Versiones";
    private const string CarpetaRegistros = "_Registros";
    private const string NombreBloqueo = ".bloqueo";
    private const string Parcial = ".parcial";

    /// <summary>Por encima de este número de ficheros y porcentaje a apartar, se exige --forzar.</summary>
    private const int UmbralEliminadosFicheros = 50;
    private const double UmbralEliminadosPorcentaje = 0.10;

    private static readonly HashSet<string> NombresIgnorados = new(StringComparer.OrdinalIgnoreCase)
        { "Thumbs.db", "desktop.ini", ".DS_Store" };

    private static readonly HashSet<string> NombresReservados = new(StringComparer.OrdinalIgnoreCase)
        { NombreManifiesto, CarpetaEliminados, CarpetaVersiones, CarpetaRegistros, NombreBloqueo };

    private static readonly EnumerationOptions TodoRecursivo = new()
    {
        RecurseSubdirectories = true,
        AttributesToSkip = 0,          // también ocultos y de sistema
        IgnoreInaccessible = false,    // mejor fallar que hacer un backup incompleto sin saberlo
    };

    private sealed record Entrada(long Tamano, DateTime FechaModUtc, string Hash);

    // ───────────────────────────── BACKUP ─────────────────────────────

    public static int Ejecutar(IReadOnlyList<string> carpetas, string dirBackup, bool forzar)
    {
        dirBackup = Path.GetFullPath(dirBackup);
        var origenes = carpetas.Select(c => Path.GetFullPath(c).TrimEnd('\\')).ToList();

        // ── Comprobaciones previas: si algo no cuadra, no se toca nada ──
        foreach (var o in origenes)
        {
            if (!Directory.Exists(o))
            {
                Console.Error.WriteLine($"No existe la carpeta a copiar: {o}");
                Console.Error.WriteLine("¿Está conectado el disco? No se ha modificado nada.");
                return 1;
            }
            if (!Directory.EnumerateFiles(o, "*", TodoRecursivo).Any())
            {
                Console.Error.WriteLine($"La carpeta a copiar está vacía: {o}. No se ha modificado nada.");
                return 1;
            }
            if (Dentro(dirBackup, o) || Dentro(o, dirBackup))
            {
                Console.Error.WriteLine($"El backup no puede estar dentro de {o} (ni al revés).");
                return 1;
            }
            if (NombresReservados.Contains(Path.GetFileName(o)))
            {
                Console.Error.WriteLine($"Nombre de carpeta reservado: {Path.GetFileName(o)}");
                return 1;
            }
        }
        var repetido = origenes.GroupBy(o => Path.GetFileName(o), StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault(g => g.Count() > 1);
        if (repetido is not null)
        {
            Console.Error.WriteLine($"Dos carpetas con el mismo nombre ({repetido.Key}): chocarían en el backup.");
            return 1;
        }

        Directory.CreateDirectory(dirBackup);
        using var bloqueo = Bloquear(dirBackup);
        if (bloqueo is null) return 1;

        var marca = DateTime.Now.ToString("yyyy-MM-dd_HHmmss");
        var rutaLog = Path.Combine(dirBackup, CarpetaRegistros, $"backup-{marca}.csv");
        Directory.CreateDirectory(Path.GetDirectoryName(rutaLog)!);
        using var log = new StreamWriter(rutaLog, false, new UTF8Encoding(true));
        log.WriteLine("resultado;ruta;detalle");

        Console.WriteLine($"Backup de: {string.Join(", ", origenes)}");
        Console.WriteLine($"Destino:   {dirBackup}");
        foreach (var o in origenes)
            if (string.Equals(Path.GetPathRoot(o), Path.GetPathRoot(dirBackup), StringComparison.OrdinalIgnoreCase))
                Console.WriteLine($"  AVISO: {o} y el backup están en la misma unidad; si falla el disco se pierden ambos.");

        var resumen = new Dictionary<string, int>();
        void Registrar(string resultado, string rel, string detalle = "")
        {
            resumen[resultado] = resumen.GetValueOrDefault(resultado) + 1;
            log.WriteLine($"{resultado};{Csv(rel)};{Csv(detalle)}");
            if (resultado is "ERROR") Console.WriteLine($"  ERROR {rel}: {detalle}");
        }

        var manifiesto = LeerManifiesto(dirBackup);

        // Restos de una ejecución interrumpida.
        foreach (var o in origenes)
        {
            var raiz = Path.Combine(dirBackup, Path.GetFileName(o));
            if (!Directory.Exists(raiz)) continue;
            foreach (var p in Directory.EnumerateFiles(raiz, "*" + Parcial, TodoRecursivo))
                File.Delete(p);
        }

        // ── Qué hay en origen y qué hay en el backup ──
        Console.WriteLine("Leyendo carpetas...");
        var enOrigen = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase); // rel → ruta origen
        foreach (var o in origenes)
        {
            var nombre = Path.GetFileName(o);
            foreach (var f in Directory.EnumerateFiles(o, "*", TodoRecursivo))
            {
                if (Ignorado(f)) continue;
                enOrigen[Path.Combine(nombre, Path.GetRelativePath(o, f))] = f;
            }
        }

        var enBackup = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var o in origenes)
        {
            var raiz = Path.Combine(dirBackup, Path.GetFileName(o));
            if (!Directory.Exists(raiz)) continue;
            foreach (var f in Directory.EnumerateFiles(raiz, "*", TodoRecursivo))
                if (!Ignorado(f)) enBackup.Add(Path.GetRelativePath(dirBackup, f));
        }

        var aApartar = enBackup.Where(r => !enOrigen.ContainsKey(r)).OrderBy(r => r, StringComparer.OrdinalIgnoreCase).ToList();
        Console.WriteLine($"{enOrigen.Count} ficheros en origen, {enBackup.Count} en el backup, {aApartar.Count} ya no están en origen.");

        if (!forzar && aApartar.Count > UmbralEliminadosFicheros &&
            aApartar.Count > enBackup.Count * UmbralEliminadosPorcentaje)
        {
            var msg = $"Han desaparecido del origen {aApartar.Count} de {enBackup.Count} ficheros. " +
                      "Puede ser un borrado accidental o un disco mal montado, así que no se ha modificado nada. " +
                      "Si es correcto, repite con --forzar.";
            Console.Error.WriteLine(msg);
            log.WriteLine($"ABORTADO;;{Csv(msg)}");
            return 3;
        }

        // ── Copiar lo nuevo o cambiado ──
        try
        {
            var n = 0;
            foreach (var (rel, origen) in enOrigen)
            {
                if (++n % 1000 == 0) Console.WriteLine($"  {n}/{enOrigen.Count}...");
                try
                {
                    var (resultado, detalle) = CopiarSiHaceFalta(rel, origen, dirBackup, manifiesto, marca);
                    Registrar(resultado, rel, detalle);
                }
                catch (Exception ex)
                {
                    Registrar("ERROR", rel, ex.Message);
                }
            }

            // ── Apartar lo que ya no está en origen ──
            foreach (var rel in aApartar)
            {
                try
                {
                    var destino = Path.Combine(dirBackup, CarpetaEliminados, marca, rel);
                    Directory.CreateDirectory(Path.GetDirectoryName(destino)!);
                    File.Move(Path.Combine(dirBackup, rel), destino);
                    manifiesto.Remove(rel);
                    Registrar("APARTADO", rel, $"ya no está en origen → {Path.Combine(CarpetaEliminados, marca)}");
                }
                catch (Exception ex)
                {
                    Registrar("ERROR", rel, ex.Message);
                }
            }

            // Entradas del manifiesto sin fichero en ninguno de los dos lados.
            foreach (var rel in manifiesto.Keys.Where(r => EsDeAlgunOrigen(r, origenes) && !enOrigen.ContainsKey(r)).ToList())
                manifiesto.Remove(rel);
        }
        finally
        {
            EscribirManifiesto(dirBackup, manifiesto);
        }

        Console.WriteLine();
        Console.WriteLine("Resumen:");
        foreach (var (clave, valor) in resumen.OrderBy(r => r.Key))
            Console.WriteLine($"  {clave,-14} {valor,7}");
        Console.WriteLine($"Registro detallado: {rutaLog}");
        return resumen.ContainsKey("ERROR") ? 1 : 0;
    }

    private static (string resultado, string detalle) CopiarSiHaceFalta(
        string rel, string origen, string dirBackup, Dictionary<string, Entrada> manifiesto, string marca)
    {
        var info = new FileInfo(origen);
        var destino = Path.Combine(dirBackup, rel);
        var existe = File.Exists(destino);

        // Camino rápido: igual que la última vez → no se lee el fichero.
        if (existe && manifiesto.TryGetValue(rel, out var e) &&
            e.Tamano == info.Length && e.FechaModUtc == info.LastWriteTimeUtc &&
            new FileInfo(destino).Length == info.Length)
            return ("SIN CAMBIOS", "");

        var hash = Program.Hash(origen);
        var resultado = "COPIADO";
        var detalle = "";

        if (existe)
        {
            if (Program.Hash(destino) == hash)
            {
                manifiesto[rel] = new Entrada(info.Length, info.LastWriteTimeUtc, hash);
                return ("REGISTRADO", "ya estaba en el backup con el mismo contenido");
            }
            var version = Path.Combine(dirBackup, CarpetaVersiones, marca, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(version)!);
            File.Move(destino, version);
            resultado = "ACTUALIZADO";
            detalle = $"ha cambiado en origen; versión anterior en {Path.Combine(CarpetaVersiones, marca)}";
        }

        Directory.CreateDirectory(Path.GetDirectoryName(destino)!);
        var temporal = destino + Parcial;
        File.Copy(origen, temporal, overwrite: true);
        if (Program.Hash(temporal) != hash)
        {
            File.Delete(temporal);
            throw new IOException("la copia no coincide con el original");
        }
        File.Move(temporal, destino);
        File.SetLastWriteTimeUtc(destino, info.LastWriteTimeUtc);
        File.SetCreationTimeUtc(destino, info.CreationTimeUtc);
        manifiesto[rel] = new Entrada(info.Length, info.LastWriteTimeUtc, hash);
        return (resultado, detalle);
    }

    // ───────────────────────────── VERIFICAR ─────────────────────────────

    public static int Verificar(string dirBackup)
    {
        dirBackup = Path.GetFullPath(dirBackup);
        if (!File.Exists(Path.Combine(dirBackup, NombreManifiesto)))
        {
            Console.Error.WriteLine($"No hay manifiesto en {dirBackup}. ¿Es un directorio de backup?");
            return 1;
        }
        using var bloqueo = Bloquear(dirBackup);
        if (bloqueo is null) return 1;

        var manifiesto = LeerManifiesto(dirBackup);
        var rutaLog = Path.Combine(dirBackup, CarpetaRegistros, $"verificacion-{DateTime.Now:yyyy-MM-dd_HHmmss}.csv");
        Directory.CreateDirectory(Path.GetDirectoryName(rutaLog)!);
        using var log = new StreamWriter(rutaLog, false, new UTF8Encoding(true));
        log.WriteLine("resultado;ruta;detalle");

        var resumen = new Dictionary<string, int>();
        void Registrar(string resultado, string rel, string detalle = "")
        {
            resumen[resultado] = resumen.GetValueOrDefault(resultado) + 1;
            if (resultado is not "OK") // el registro solo lista los problemas
            {
                log.WriteLine($"{resultado};{Csv(rel)};{Csv(detalle)}");
                Console.WriteLine($"  {resultado} {rel} {detalle}");
            }
        }

        Console.WriteLine($"Verificando {manifiesto.Count} ficheros de {dirBackup}...");
        var n = 0;
        foreach (var (rel, e) in manifiesto.OrderBy(m => m.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (++n % 1000 == 0) Console.WriteLine($"  {n}/{manifiesto.Count}...");
            var ruta = Path.Combine(dirBackup, rel);
            try
            {
                if (!File.Exists(ruta)) Registrar("FALTA", rel);
                else if (Program.Hash(ruta) != e.Hash) Registrar("CORRUPTO", rel, "el contenido no coincide con el manifiesto");
                else Registrar("OK", rel);
            }
            catch (Exception ex)
            {
                Registrar("ERROR", rel, ex.Message);
            }
        }

        // Ficheros en el backup que el manifiesto no conoce.
        foreach (var dir in Directory.EnumerateDirectories(dirBackup))
        {
            if (NombresReservados.Contains(Path.GetFileName(dir))) continue;
            foreach (var f in Directory.EnumerateFiles(dir, "*", TodoRecursivo))
            {
                var rel = Path.GetRelativePath(dirBackup, f);
                if (!Ignorado(f) && !manifiesto.ContainsKey(rel))
                    Registrar("NO REGISTRADO", rel, "está en el backup pero no en el manifiesto");
            }
        }

        Console.WriteLine();
        Console.WriteLine("Resumen:");
        foreach (var (clave, valor) in resumen.OrderBy(r => r.Key))
            Console.WriteLine($"  {clave,-14} {valor,7}");
        Console.WriteLine($"Registro: {rutaLog}");
        return resumen.Keys.Any(k => k is not "OK") ? 1 : 0;
    }

    // ───────────────────────────── utilidades ─────────────────────────────

    /// <summary>
    /// Impide dos ejecuciones simultáneas sobre el mismo backup. Si hay otra en marcha (p.ej. el backup
    /// semanal y la verificación mensual arrancan a la vez al encender el PC), espera a que termine.
    /// </summary>
    private static FileStream? Bloquear(string dirBackup)
    {
        var limite = DateTime.Now.AddHours(6);
        var avisado = false;
        while (true)
        {
            try
            {
                return new FileStream(Path.Combine(dirBackup, NombreBloqueo), FileMode.OpenOrCreate,
                    FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
            }
            catch (IOException)
            {
                if (DateTime.Now > limite)
                {
                    Console.Error.WriteLine("Otra copia o verificación lleva más de 6 horas en marcha sobre este backup.");
                    return null;
                }
                if (!avisado) Console.WriteLine("Hay otra copia o verificación en marcha; esperando a que termine...");
                avisado = true;
                Thread.Sleep(TimeSpan.FromSeconds(30));
            }
        }
    }

    private static Dictionary<string, Entrada> LeerManifiesto(string dirBackup)
    {
        var m = new Dictionary<string, Entrada>(StringComparer.OrdinalIgnoreCase);
        var ruta = Path.Combine(dirBackup, NombreManifiesto);
        if (!File.Exists(ruta)) return m;
        foreach (var linea in File.ReadLines(ruta, Encoding.UTF8).Skip(1))
        {
            // Separado por tabuladores: Windows no permite tabuladores en nombres de fichero.
            var c = linea.Split('\t');
            if (c.Length != 4) continue;
            m[c[0]] = new Entrada(long.Parse(c[1], CultureInfo.InvariantCulture),
                DateTime.Parse(c[2], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind), c[3]);
        }
        return m;
    }

    private static void EscribirManifiesto(string dirBackup, Dictionary<string, Entrada> manifiesto)
    {
        var ruta = Path.Combine(dirBackup, NombreManifiesto);
        var temporal = ruta + Parcial;
        using (var w = new StreamWriter(temporal, false, new UTF8Encoding(false)))
        {
            w.WriteLine("ruta\ttamano\tfecha_mod_utc\tsha256");
            foreach (var (rel, e) in manifiesto.OrderBy(m => m.Key, StringComparer.OrdinalIgnoreCase))
                w.WriteLine($"{rel}\t{e.Tamano.ToString(CultureInfo.InvariantCulture)}\t" +
                            $"{e.FechaModUtc.ToString("o", CultureInfo.InvariantCulture)}\t{e.Hash}");
        }
        File.Move(temporal, ruta, overwrite: true);
    }

    private static bool Ignorado(string ruta)
    {
        var nombre = Path.GetFileName(ruta);
        return NombresIgnorados.Contains(nombre) || nombre.EndsWith(Parcial, StringComparison.OrdinalIgnoreCase);
    }

    private static bool EsDeAlgunOrigen(string rel, IEnumerable<string> origenes) =>
        origenes.Any(o => rel.StartsWith(Path.GetFileName(o) + "\\", StringComparison.OrdinalIgnoreCase));

    private static bool Dentro(string ruta, string carpeta) =>
        string.Equals(ruta.TrimEnd('\\'), carpeta.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase) ||
        ruta.StartsWith(carpeta.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);

    private static string Csv(string s) =>
        s.Contains(';') || s.Contains('"') ? $"\"{s.Replace("\"", "\"\"")}\"" : s;
}
