using System.Collections.Concurrent;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Net;
using System.Numerics;
using System.Runtime.Versioning;
using System.Text;

namespace es.fotos.distribucion;

/// <summary>
/// Busca fotos visualmente iguales aunque sean ficheros distintos (reenvíos de WhatsApp recomprimidos,
/// foto de cámara + copia compartida, ráfagas...) y genera un informe HTML con miniaturas para revisarlas.
/// No borra ni mueve nada: eso se hace después, a mano, con --apartar.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class InformeDuplicados
{
    public const string CarpetaApartadas = "_Apartadas";

    private static readonly HashSet<string> Extensiones = new(StringComparer.OrdinalIgnoreCase)
        { ".jpg", ".jpeg", ".png", ".bmp", ".gif" };

    // Huella de 16x16 = 256 bits. Medido sobre fotos reales: reenvíos/recompresiones 0-9, fotos seguidas
    // casi iguales ~15, fotos distintas de pantallas o documentos 18-75, fotos distintas en general >30.
    private const int Lado = 16;
    private const int DistanciaMaxima = 16;

    private sealed record Huella(string Ruta, ulong[] Hash, int Ancho, int Alto, long Bytes, DateTime Fecha);

    private static int Distancia(ulong[] a, ulong[] b)
    {
        var d = 0;
        for (var i = 0; i < a.Length; i++) d += BitOperations.PopCount(a[i] ^ b[i]);
        return d;
    }

    public static int Generar(string carpeta)
    {
        var ficheros = Directory.EnumerateFiles(carpeta, "*", SearchOption.AllDirectories)
            .Where(f => Extensiones.Contains(Path.GetExtension(f)))
            .Where(f => !Path.GetRelativePath(carpeta, f).Split('\\').Any(p => p.StartsWith('_') || p.StartsWith('.')))
            .ToList();
        Console.WriteLine($"Analizando {ficheros.Count} imágenes en {carpeta} (puede tardar varios minutos)...");

        var huellas = new ConcurrentBag<Huella>();
        var descartadas = 0;
        var hechas = 0;
        Parallel.ForEach(ficheros, new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount }, f =>
        {
            var h = CalcularHuella(f);
            if (h is null) Interlocked.Increment(ref descartadas);
            else huellas.Add(h);
            var n = Interlocked.Increment(ref hechas);
            if (n % 1000 == 0) Console.WriteLine($"  {n}/{ficheros.Count}...");
        });

        var grupos = Agrupar(huellas.OrderBy(h => h.Ruta, StringComparer.OrdinalIgnoreCase).ToList());
        Console.WriteLine($"Grupos de posibles duplicados: {grupos.Count} ({grupos.Sum(g => g.Count)} fotos). " +
                          $"Ignoradas (ilegibles o casi en blanco, p.ej. capturas de texto): {descartadas}.");

        var rutaHtml = Path.Combine(Environment.CurrentDirectory, $"duplicados-{DateTime.Now:yyyyMMdd-HHmmss}.html");
        File.WriteAllText(rutaHtml, GenerarHtml(carpeta, grupos), new UTF8Encoding(false));
        Console.WriteLine($"Informe: {rutaHtml}");
        return 0;
    }

    /// <summary>
    /// Agrupa sin encadenar: cada grupo son las fotos cercanas a una foto "semilla", para que
    /// A≈B y B≈C no acaben juntando A con C cuando no se parecen.
    /// </summary>
    private static List<List<Huella>> Agrupar(List<Huella> huellas)
    {
        var asignada = new bool[huellas.Count];
        var grupos = new List<List<Huella>>();
        for (var i = 0; i < huellas.Count; i++)
        {
            if (asignada[i]) continue;
            var grupo = new List<Huella> { huellas[i] };
            for (var j = i + 1; j < huellas.Count; j++)
            {
                if (asignada[j]) continue;
                if (Distancia(huellas[i].Hash, huellas[j].Hash) > DistanciaMaxima) continue;
                if (!ProporcionSimilar(huellas[i], huellas[j])) continue;
                grupo.Add(huellas[j]);
                asignada[j] = true;
            }
            if (grupo.Count > 1)
            {
                asignada[i] = true;
                grupos.Add(grupo.OrderByDescending(h => (long)h.Ancho * h.Alto).ThenByDescending(h => h.Bytes).ToList());
            }
        }
        return grupos.OrderBy(g => g.Min(h => h.Fecha)).ToList();
    }

    private static bool ProporcionSimilar(Huella a, Huella b)
    {
        double ra = (double)a.Ancho / a.Alto, rb = (double)b.Ancho / b.Alto;
        return Math.Abs(ra - rb) / Math.Max(ra, rb) < 0.05;
    }

    private static Huella? CalcularHuella(string ruta)
    {
        try
        {
            using var fs = File.OpenRead(ruta);
            using var img = Image.FromStream(fs, false, false);
            Orientar(img);

            // Descartar imágenes casi en blanco (capturas de texto, documentos): todas se "parecen".
            using (var muestra = Reducir(img, 16, 16))
            {
                var claros = 0;
                for (var y = 0; y < 16; y++)
                    for (var x = 0; x < 16; x++)
                        if (muestra.GetPixel(x, y).GetBrightness() > 0.9f) claros++;
                if (claros > 256 * 0.6) return null;
            }

            // dHash: compara cada píxel con su vecino de la derecha en una versión reducida de 17x16.
            var hash = new ulong[Lado * Lado / 64];
            using (var r = Reducir(img, Lado + 1, Lado))
            {
                var bit = 0;
                for (var y = 0; y < Lado; y++)
                    for (var x = 0; x < Lado; x++, bit++)
                        if (r.GetPixel(x, y).GetBrightness() > r.GetPixel(x + 1, y).GetBrightness())
                            hash[bit / 64] |= 1UL << (bit % 64);
            }

            var info = new FileInfo(ruta);
            return new Huella(ruta, hash, img.Width, img.Height, info.Length, info.LastWriteTime);
        }
        catch
        {
            return null;
        }
    }

    private static Bitmap Reducir(Image img, int ancho, int alto)
    {
        var bmp = new Bitmap(ancho, alto);
        using var g = Graphics.FromImage(bmp);
        g.InterpolationMode = InterpolationMode.HighQualityBilinear;
        g.DrawImage(img, 0, 0, ancho, alto);
        return bmp;
    }

    /// <summary>Aplica la orientación EXIF, para que una foto girada y su copia "ya girada" coincidan.</summary>
    private static void Orientar(Image img)
    {
        const int tagOrientacion = 0x0112;
        if (!img.PropertyIdList.Contains(tagOrientacion)) return;
        var giro = img.GetPropertyItem(tagOrientacion)!.Value![0] switch
        {
            2 => RotateFlipType.RotateNoneFlipX,
            3 => RotateFlipType.Rotate180FlipNone,
            4 => RotateFlipType.Rotate180FlipX,
            5 => RotateFlipType.Rotate90FlipX,
            6 => RotateFlipType.Rotate90FlipNone,
            7 => RotateFlipType.Rotate270FlipX,
            8 => RotateFlipType.Rotate270FlipNone,
            _ => RotateFlipType.RotateNoneFlipNone,
        };
        if (giro != RotateFlipType.RotateNoneFlipNone) img.RotateFlip(giro);
    }

    private static string Miniatura(string ruta)
    {
        try
        {
            using var fs = File.OpenRead(ruta);
            using var img = Image.FromStream(fs, false, false);
            Orientar(img);
            var escala = Math.Min(220.0 / img.Width, 220.0 / img.Height);
            using var bmp = new Bitmap(img, Math.Max(1, (int)(img.Width * escala)), Math.Max(1, (int)(img.Height * escala)));
            using var ms = new MemoryStream();
            var codec = ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);
            using var p = new EncoderParameters(1);
            p.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 70L);
            bmp.Save(ms, codec, p);
            return "data:image/jpeg;base64," + Convert.ToBase64String(ms.ToArray());
        }
        catch
        {
            return "";
        }
    }

    private static string GenerarHtml(string carpeta, List<List<Huella>> grupos)
    {
        var sb = new StringBuilder();
        sb.Append($$"""
            <!DOCTYPE html>
            <html lang="es"><head><meta charset="utf-8"><title>Posibles duplicados</title>
            <style>
              body { font-family: system-ui, sans-serif; margin: 0; background: #f4f4f4; color: #222; }
              header { position: sticky; top: 0; background: #fff; padding: 12px 20px; border-bottom: 1px solid #ccc; z-index: 1; }
              header p { margin: 4px 0; font-size: 14px; color: #555; }
              button { font-size: 14px; padding: 6px 12px; margin-right: 8px; cursor: pointer; }
              .grupo { background: #fff; margin: 14px 20px; padding: 10px 14px; border-radius: 6px; }
              .grupo h3 { margin: 0 0 8px; font-size: 14px; color: #666; font-weight: normal; }
              .fotos { display: flex; flex-wrap: wrap; gap: 12px; }
              label.foto { width: 230px; font-size: 12px; border: 2px solid transparent; padding: 4px; border-radius: 4px; cursor: pointer; }
              label.foto:has(input:checked) { border-color: #c0392b; background: #fdecea; }
              label.foto img { display: block; max-width: 220px; max-height: 220px; margin-bottom: 4px; }
              .mejor { color: #1e7e34; font-weight: bold; }
              .ruta { word-break: break-all; }
            </style></head><body>
            <header>
              <strong>{{grupos.Count}} grupos de posibles duplicados</strong> en {{WebUtility.HtmlEncode(carpeta)}}
              — marcadas: <span id="n">0</span>
              <p>Marca las fotos que NO quieres conservar. En cada grupo, la primera es la de mayor resolución.
                 Luego pulsa "Descargar lista" y ejecuta: <code>es.fotos.distribucion.exe --apartar apartar.txt</code>
                 (las mueve a {{CarpetaApartadas}}, no las borra).</p>
              <button onclick="marcarResto()">Marcar todas menos la primera de cada grupo</button>
              <button onclick="desmarcar()">Desmarcar todo</button>
              <button onclick="descargar()">Descargar lista</button>
            </header>
            """);

        var num = 0;
        foreach (var g in grupos)
        {
            num++;
            sb.Append($"<div class=\"grupo\"><h3>Grupo {num} · {g.Count} fotos</h3><div class=\"fotos\">");
            for (var i = 0; i < g.Count; i++)
            {
                var h = g[i];
                var rel = Path.GetRelativePath(carpeta, h.Ruta);
                sb.Append($"""
                    <label class="foto"><img loading="lazy" src="{Miniatura(h.Ruta)}">
                    <input type="checkbox" data-ruta="{WebUtility.HtmlEncode(h.Ruta)}" onchange="contar()">
                    {(i == 0 ? "<span class=\"mejor\">★ mayor resolución</span><br>" : "")}
                    <a class="ruta" href="file:///{WebUtility.HtmlEncode(h.Ruta.Replace('\\', '/'))}" target="_blank">{WebUtility.HtmlEncode(rel)}</a><br>
                    {h.Ancho}×{h.Alto} · {h.Bytes / 1024:N0} KB · {h.Fecha:dd/MM/yyyy HH:mm}</label>
                    """);
            }
            sb.Append("</div></div>");
        }

        sb.Append("""
            <script>
              const cajas = () => [...document.querySelectorAll('input[type=checkbox]')];
              function contar() { document.getElementById('n').textContent = cajas().filter(c => c.checked).length; }
              function desmarcar() { cajas().forEach(c => c.checked = false); contar(); }
              function marcarResto() {
                document.querySelectorAll('.grupo').forEach(g =>
                  g.querySelectorAll('input[type=checkbox]').forEach((c, i) => c.checked = i > 0));
                contar();
              }
              function descargar() {
                const lista = cajas().filter(c => c.checked).map(c => c.dataset.ruta).join('\r\n');
                const a = document.createElement('a');
                a.href = URL.createObjectURL(new Blob([lista], { type: 'text/plain' }));
                a.download = 'apartar.txt';
                a.click();
              }
            </script></body></html>
            """);
        return sb.ToString();
    }

    /// <summary>Mueve los ficheros de la lista a destino\_Apartadas\ruta-relativa. Solo acepta ficheros dentro de destino.</summary>
    public static int Apartar(string destino, string rutaLista)
    {
        if (!File.Exists(rutaLista))
        {
            Console.Error.WriteLine($"No existe la lista: {rutaLista}");
            return 1;
        }

        var raiz = destino.TrimEnd('\\') + "\\";
        int movidos = 0, errores = 0;
        foreach (var linea in File.ReadAllLines(rutaLista).Select(l => l.Trim()).Where(l => l.Length > 0))
        {
            var ruta = Path.GetFullPath(linea);
            var rel = Path.GetRelativePath(destino, ruta);
            if (!ruta.StartsWith(raiz, StringComparison.OrdinalIgnoreCase) || rel.StartsWith(CarpetaApartadas + "\\", StringComparison.OrdinalIgnoreCase))
            {
                Console.WriteLine($"  Ignorado (fuera de {destino} o ya apartado): {ruta}");
                errores++;
                continue;
            }
            if (!File.Exists(ruta))
            {
                Console.WriteLine($"  No existe: {ruta}");
                errores++;
                continue;
            }
            var nueva = Path.Combine(destino, CarpetaApartadas, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(nueva)!);
            File.Move(ruta, nueva);
            Console.WriteLine($"  Apartado: {rel}");
            movidos++;
        }
        Console.WriteLine($"Movidos a {Path.Combine(destino, CarpetaApartadas)}: {movidos}. Con problemas: {errores}.");
        return errores > 0 ? 1 : 0;
    }
}
