using System.Buffers.Binary;
using System.Net.WebSockets;
using System.Text;

namespace Mirra;

/// <summary>Relay grátis pelo Worker da Cloudflare (reserva do <see cref="Tunel"/> quando nada direto funciona): WebSocket
/// em /ws/{sala}/pcr; o Durable Object repassa as mensagens binárias para o /celr do celular. Os pacotes do túnel (já
/// cifrados) vão em lotes [tamanho u16][pacote]... a cada 15 ms ou 48 KB, para gastar poucas mensagens (o plano grátis
/// conta 20 mensagens recebidas pelo Worker como 1 pedido; 100 mil pedidos/dia). "ping" a cada 30 s (o Worker
/// responde sozinho, sem acordar o objeto). Cada mensagem mandada/recebida passa por <see cref="Contar"/> (cota do dia).</summary>
sealed class RelayWs : IDisposable
{
    const int LOTE = 48 * 1024, MAX = 64 * 1024;
    readonly ClientWebSocket ws = new();
    readonly object trava = new();
    byte[] lote = new byte[MAX], livre = new byte[MAX];
    int nLote;
    readonly AutoResetEvent sinal = new(false);
    volatile bool fechado;
    public bool Ligado => !fechado && ws.State == WebSocketState.Open;
    /// <summary>Pacote recebido (buffer, início, tamanho), na thread de recepção do relay.</summary>
    public Action<byte[], int, int>? Recebeu;
    /// <summary>Conta mensagens (mandadas + recebidas); false = cota do dia acabou e o relay fecha.</summary>
    public static Func<int, bool>? Contar;

    public static async Task<RelayWs?> AbrirAsync(string url, string chave, string sala, string lado, int ms)
    {
        var r = new RelayWs();
        try
        {
            if (Contar != null && !Contar(1)) { Base.Log("relay: cota do dia acabou"); r.Dispose(); return null; }
            r.ws.Options.SetRequestHeader("Authorization", "Bearer " + chave);
            r.ws.Options.KeepAliveInterval = TimeSpan.Zero;
            using var cts = new CancellationTokenSource(ms);
            var uri = new Uri(url.TrimEnd('/').Replace("https://", "wss://").Replace("http://", "ws://") + $"/ws/{sala}/{lado}");
            await r.ws.ConnectAsync(uri, cts.Token);
            new Thread(r.LacoEnvio) { IsBackground = true, Name = "Mirra-RelayTx" }.Start();
            new Thread(r.LacoRecepcao) { IsBackground = true, Name = "Mirra-RelayRx" }.Start();
            return r;
        }
        catch (Exception e) { Base.Log("relay: " + e.Message); r.Dispose(); return null; }
    }

    /// <summary>Põe um pacote no lote (descarta se o lote estiver cheio: a entrega confiável do túnel reenvia).</summary>
    public void Enviar(byte[] p)
    {
        if (fechado || p.Length > 4096) return;
        lock (trava)
        {
            if (nLote + 2 + p.Length > MAX) return;
            BinaryPrimitives.WriteUInt16BigEndian(lote.AsSpan(nLote), (ushort)p.Length);
            p.CopyTo(lote, nLote + 2);
            nLote += 2 + p.Length;
            if (nLote < LOTE) return;
        }
        sinal.Set();
    }

    void LacoEnvio()
    {
        long tPing = Environment.TickCount64;
        try
        {
            while (!fechado)
            {
                sinal.WaitOne(15);
                byte[] b; int n;
                lock (trava) { b = lote; n = nLote; lote = livre; livre = b; nLote = 0; }
                if (n > 0)
                {
                    if (Contar != null && !Contar(1)) { Base.Log("relay: cota do dia acabou, fechando"); break; }
                    ws.SendAsync(b.AsMemory(0, n), WebSocketMessageType.Binary, true, CancellationToken.None).AsTask().GetAwaiter().GetResult();
                }
                if (Environment.TickCount64 - tPing > 30_000)
                {
                    tPing = Environment.TickCount64;
                    ws.SendAsync(Encoding.ASCII.GetBytes("ping").AsMemory(), WebSocketMessageType.Text, true, CancellationToken.None).AsTask().GetAwaiter().GetResult();
                }
            }
        }
        catch (Exception e) { if (!fechado) Base.Log("relay: envio: " + e.Message); }
        Dispose();
    }

    void LacoRecepcao()
    {
        var buf = new byte[1 << 20];
        try
        {
            while (!fechado)
            {
                int n = 0;
                ValueWebSocketReceiveResult res;
                do
                {
                    if (n >= buf.Length) throw new Exception("mensagem grande demais");
                    res = ws.ReceiveAsync(buf.AsMemory(n), CancellationToken.None).AsTask().GetAwaiter().GetResult();
                    if (res.MessageType == WebSocketMessageType.Close) throw new Exception("worker fechou");
                    n += res.Count;
                } while (!res.EndOfMessage);
                if (res.MessageType != WebSocketMessageType.Binary) continue; // "pong"
                if (Contar != null && !Contar(1)) { Base.Log("relay: cota do dia acabou, fechando"); break; }
                for (int p = 0; p + 2 <= n;)
                {
                    int t = BinaryPrimitives.ReadUInt16BigEndian(buf.AsSpan(p));
                    if (p + 2 + t > n) break;
                    try { Recebeu?.Invoke(buf, p + 2, t); } catch { }
                    p += 2 + t;
                }
            }
        }
        catch (Exception e) { if (!fechado) Base.Log("relay: " + e.Message); }
        Dispose();
    }

    public void Dispose()
    {
        if (fechado) return;
        fechado = true;
        sinal.Set();
        try { ws.Abort(); } catch { }
        try { ws.Dispose(); } catch { }
    }
}
