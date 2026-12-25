using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace AvaSnap.Services;

/// <summary>相対深度マップ。<see cref="Data"/> は行優先・長さ Width*Height、値 0..1
/// (1 = 最も手前)。モデル出力解像度そのまま(数百px)で返し、拡大は利用側(GPU)に任せる
/// ── 深度は低周波なので粗くて足りるうえ、4K/8K のフルサイズ float 配列を避けられる。</summary>
public sealed record DepthMap(float[] Data, int Width, int Height)
{
    /// <summary>アバター/背景それぞれだけの深度(<see cref="SplitByAvatar"/>)。推定深度は粗く、
    /// 輪郭の数十pxで両者が混ざるため、輪郭付近の値を捨てて各レイヤーの内側から埋め直した
    /// もの。アバター無しなら null。</summary>
    public float[]? AvatarData { get; init; }
    public float[]? BackgroundData { get; init; }

    /// <summary>アバターのアルファで深度を2レイヤーに分ける。
    /// <paramref name="photoWidth"/>/<paramref name="photoHeight"/> は推定に使った合成の寸法。</summary>
    public DepthMap SplitByAvatar(AvatarAlpha avatar, int photoWidth, int photoHeight)
    {
        float[] alpha = avatar.ToCoverage(photoWidth, photoHeight, Width, Height);
        var inside = new float[alpha.Length];
        var outside = new float[alpha.Length];
        for (int y = 0; y < Height; y++)
        for (int x = 0; x < Width; x++)
        {
            float min = 1f, max = 0f;
            for (int dy = -2; dy <= 2; dy++)
            for (int dx = -2; dx <= 2; dx++)
            {
                int xx = Math.Clamp(x + dx, 0, Width - 1), yy = Math.Clamp(y + dy, 0, Height - 1);
                float a = alpha[yy * Width + xx];
                if (a > max) max = a;
                if (Math.Abs(dx) <= 1 && Math.Abs(dy) <= 1 && a < min) min = a;
            }
            inside[y * Width + x] = min > 0.9f ? 1f : 0f;
            outside[y * Width + x] = max < 0.02f ? 1f : 0f;
        }
        float[] background = FillFrom(Data, outside, Width, Height) ?? Data;

        // 髪の先のような細い部分は、推定がアバターを見落として背景の深度になっていることが
        // ある。そのまま使うとそこだけ背景と一緒にぼけて消えるので、付近のアバターの平均より
        // 裏の背景に近い値は捨て、周りのアバターの深度で埋める。
        float[] nearby = LocalMean(Data, inside, Width, Height, Math.Max(4, Math.Max(Width, Height) / 6));
        for (int i = 0; i < inside.Length; i++)
            if (inside[i] > 0 && Math.Abs(Data[i] - background[i]) < Math.Abs(Data[i] - nearby[i])) inside[i] = 0f;

        return this with
        {
            AvatarData = FillFrom(Data, inside, Width, Height) ?? Data,
            BackgroundData = background,
        };
    }

    /// <summary>重み付きの平均(1辺 2*radius+1 の正方形、累積和で計算)。重みの無い所は 0。</summary>
    private static float[] LocalMean(float[] data, float[] weight, int w, int h, int radius)
    {
        var sum = new double[(w + 1) * (h + 1)];
        var total = new double[(w + 1) * (h + 1)];
        for (int y = 0; y < h; y++)
        {
            double rowSum = 0, rowTotal = 0;
            for (int x = 0; x < w; x++)
            {
                rowSum += data[y * w + x] * weight[y * w + x];
                rowTotal += weight[y * w + x];
                int i = (y + 1) * (w + 1) + x + 1;
                sum[i] = sum[i - w - 1] + rowSum;
                total[i] = total[i - w - 1] + rowTotal;
            }
        }
        var result = new float[data.Length];
        for (int y = 0; y < h; y++)
        for (int x = 0; x < w; x++)
        {
            int top = Math.Max(0, y - radius) * (w + 1), bottom = Math.Min(h, y + radius + 1) * (w + 1);
            int left = Math.Max(0, x - radius), right = Math.Min(w, x + radius + 1);
            double count = total[bottom + right] - total[bottom + left] - total[top + right] + total[top + left];
            if (count > 0)
                result[y * w + x] = (float)((sum[bottom + right] - sum[bottom + left] - sum[top + right] + sum[top + left]) / count);
        }
        return result;
    }

    /// <summary>重み 1 の画素だけを信用し、残りを周囲から滑らかに埋める(縮小しながら
    /// 平均 → 拡大しながら穴埋め)。信用できる画素が無ければ null。</summary>
    private static float[]? FillFrom(float[] data, float[] weight, int w, int h)
    {
        var levels = new List<(float[] Sum, float[] Weight, int W, int H)>();
        var sum = new float[data.Length];
        bool any = false;
        for (int i = 0; i < sum.Length; i++)
        {
            sum[i] = data[i] * weight[i];
            any |= weight[i] > 0;
        }
        if (!any) return null;
        levels.Add((sum, weight, w, h));
        while (levels[^1].W > 1 || levels[^1].H > 1)
        {
            var (ps, pw, pW, pH) = levels[^1];
            int nw = (pW + 1) / 2, nh = (pH + 1) / 2;
            var ns = new float[nw * nh];
            var nwt = new float[nw * nh];
            for (int y = 0; y < pH; y++)
            for (int x = 0; x < pW; x++)
            {
                int d = y / 2 * nw + x / 2;
                ns[d] += ps[y * pW + x] / 4f;
                nwt[d] += pw[y * pW + x] / 4f;
            }
            levels.Add((ns, nwt, nw, nh));
        }

        float[] cur = { levels[^1].Sum[0] / levels[^1].Weight[0] };
        for (int l = levels.Count - 2; l >= 0; l--)
        {
            var (ps, pw, pW, pH) = levels[l];
            int cW = levels[l + 1].W, cH = levels[l + 1].H;
            var next = new float[pW * pH];
            for (int y = 0; y < pH; y++)
            {
                float fy = Math.Clamp((y + 0.5f) / 2f - 0.5f, 0, cH - 1);
                int y0 = (int)fy, y1 = Math.Min(y0 + 1, cH - 1);
                float ty = fy - y0;
                for (int x = 0; x < pW; x++)
                {
                    float fx = Math.Clamp((x + 0.5f) / 2f - 0.5f, 0, cW - 1);
                    int x0 = (int)fx, x1 = Math.Min(x0 + 1, cW - 1);
                    float tx = fx - x0;
                    float top = cur[y0 * cW + x0] + (cur[y0 * cW + x1] - cur[y0 * cW + x0]) * tx;
                    float bot = cur[y1 * cW + x0] + (cur[y1 * cW + x1] - cur[y1 * cW + x0]) * tx;
                    float up = top + (bot - top) * ty;
                    int i = y * pW + x;
                    // ps は重み込みの値なので、足りない重みぶんだけ粗い段で補う。
                    next[i] = ps[i] + up * (1f - Math.Min(1f, pw[i]));
                }
            }
            cur = next;
        }
        return cur;
    }
}

/// <summary>合成に載せたアバターのアルファ(BGRA の第4チャンネル)と、合成上での位置。</summary>
public sealed record AvatarAlpha(byte[] Pixels, int Stride, int Width, int Height, int Left, int Top)
{
    /// <summary>合成(<paramref name="photoWidth"/> x <paramref name="photoHeight"/>)全体を
    /// <paramref name="w"/> x <paramref name="h"/> のマスに分け、各マスの平均アルファ(0..1)を返す。</summary>
    internal float[] ToCoverage(int photoWidth, int photoHeight, int w, int h)
    {
        var sum = new long[w * h];
        for (int y = Math.Max(0, -Top); y < Height && Top + y < photoHeight; y++)
        {
            int row = (int)((long)(Top + y) * h / photoHeight) * w;
            for (int x = Math.Max(0, -Left); x < Width && Left + x < photoWidth; x++)
                sum[row + (int)((long)(Left + x) * w / photoWidth)] += Pixels[y * Stride + x * 4 + 3];
        }
        // 割り切れない寸法ではマスごとに画素数が違う(7 列のマスと 8 列のマスなど)。平均の
        // 面積で割ると、完全に覆われたマスでも 1 に届かないので、実際の画素数で割る。
        var columns = new int[w];
        var rows = new int[h];
        for (int x = 0; x < photoWidth; x++) columns[(int)((long)x * w / photoWidth)]++;
        for (int y = 0; y < photoHeight; y++) rows[(int)((long)y * h / photoHeight)]++;
        var result = new float[sum.Length];
        for (int y = 0; y < h; y++)
        for (int x = 0; x < w; x++)
            result[y * w + x] = (float)(sum[y * w + x] / (255.0 * Math.Max(1, columns[x] * rows[y])));
        return result;
    }
}

/// <summary>Depth Anything V2 Small(fp16 ONNX)による単眼深度推定。合成結果(背景 +
/// アバター)を入力に、被写界深度ぼかし用の相対深度マップを返す。ONNX Runtime +
/// DirectML EP で、アプリが既に要求している DX12 GPU 上で走る(EP 生成に失敗したら
/// CPU にフォールバック)。モデルの入出力は float32(重みのみ fp16、内部で Cast)。
/// 前処理は preprocessor_config.json に合わせる: 1/255 → ImageNet 正規化、
/// アスペクト維持で 14 の倍数へリサイズ(既定 518、高精度 1036)、NCHW。
/// 出力(逆深度・大きいほど手前)は min-max 正規化して 0..1 で返す(1 = 最も手前)。</summary>
public sealed class DepthEstimator : IDisposable
{
    private static readonly float[] Mean = { 0.485f, 0.456f, 0.406f };
    private static readonly float[] Std = { 0.229f, 0.224f, 0.225f };
    private const int PatchMultiple = 14;

    private InferenceSession? _session;
    private string _inputName = "pixel_values";
    private string _outputName = "predicted_depth";
    public bool UsingGpu { get; private set; }

    /// <summary>セッションを用意する。モデル未取得なら false + 説明。ORT 初期化に
    /// 失敗しても false(呼び出し側が機能を無効化してメッセージ表示する想定)。</summary>
    public bool TryInitialize(out string? error)
    {
        error = null;
        if (_session is not null) return true;

        if (!DepthModel.IsAvailable())
        {
            error = "深度推定モデルが未取得です。";
            return false;
        }

        try
        {
            var opts = new SessionOptions
            {
                GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
                // DirectML EP の要件
                EnableMemoryPattern = false,
                ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
            };
            try
            {
                opts.AppendExecutionProvider_DML(0);
                UsingGpu = true;
            }
            catch (Exception)
            {
                UsingGpu = false; // 既定(CPU)EP のまま
            }

            _session = new InferenceSession(DepthModel.ModelPath, opts);
            _inputName = _session.InputMetadata.Keys.FirstOrDefault() ?? _inputName;
            _outputName = _session.OutputMetadata.Keys.FirstOrDefault() ?? _outputName;
            return true;
        }
        catch (Exception ex) when (ex is OnnxRuntimeException or DllNotFoundException or BadImageFormatException or IOException)
        {
            error = "深度推定エンジンを初期化できませんでした: " + ex.Message;
            _session = null;
            return false;
        }
    }

    /// <summary>合成 BGRA(stride = <paramref name="width"/> * 4)から相対深度マップを推定する。
    /// 戻りはモデル出力解像度の <see cref="DepthMap"/>(0..1、1 = 最も手前)。失敗時は null。</summary>
    public DepthMap? Estimate(byte[] bgra, int width, int height, bool highPrecision)
    {
        if (_session is null && !TryInitialize(out _)) return null;
        if (_session is null) return null;
        if (width <= 0 || height <= 0 || bgra.Length < width * 4 * height) return null;

        try
        {
            int target = highPrecision ? 1036 : 518;
            var (rw, rh) = FitToPatchGrid(width, height, target);

            var src = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, bgra, width * 4);
            var scaled = new TransformedBitmap(src, new ScaleTransform(rw / (double)width, rh / (double)height));
            int sw = scaled.PixelWidth, sh = scaled.PixelHeight;
            var scaledPixels = new byte[sw * 4 * sh];
            scaled.CopyPixels(scaledPixels, sw * 4, 0);

            var input = new DenseTensor<float>(new[] { 1, 3, sh, sw });
            for (int y = 0; y < sh; y++)
            {
                int row = y * sw * 4;
                for (int x = 0; x < sw; x++)
                {
                    int i = row + x * 4;
                    float b = scaledPixels[i] / 255f;
                    float g = scaledPixels[i + 1] / 255f;
                    float r = scaledPixels[i + 2] / 255f;
                    input[0, 0, y, x] = (r - Mean[0]) / Std[0];
                    input[0, 1, y, x] = (g - Mean[1]) / Std[1];
                    input[0, 2, y, x] = (b - Mean[2]) / Std[2];
                }
            }

            using var results = _session.Run(new[] { NamedOnnxValue.CreateFromTensor(_inputName, input) });
            var outTensor = results.First(v => v.Name == _outputName).AsTensor<float>();

            // 出力は [1,H,W] か [1,1,H,W]。末尾2次元を H,W とみなす。
            var dims = outTensor.Dimensions;
            int oh = dims[^2], ow = dims[^1];
            var flat = outTensor.ToArray();

            float min = float.MaxValue, max = float.MinValue;
            foreach (var v in flat) { if (v < min) min = v; if (v > max) max = v; }
            float range = max - min;
            if (range < 1e-6f) range = 1f;

            int n = Math.Min(flat.Length, ow * oh);
            var data = new float[ow * oh];
            for (int k = 0; k < n; k++)
                data[k] = Math.Clamp((flat[k] - min) / range, 0f, 1f);

            return new DepthMap(data, ow, oh);
        }
        catch (Exception ex) when (ex is OnnxRuntimeException or InvalidOperationException or OverflowException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>アスペクト維持で target 内に収め、各辺を <see cref="PatchMultiple"/> の倍数に丸める。</summary>
    private static (int W, int H) FitToPatchGrid(int w, int h, int target)
    {
        double scale = Math.Min(target / (double)w, target / (double)h);
        int rw = (int)Math.Round(w * scale / PatchMultiple) * PatchMultiple;
        int rh = (int)Math.Round(h * scale / PatchMultiple) * PatchMultiple;
        rw = Math.Clamp(rw, PatchMultiple, target);
        rh = Math.Clamp(rh, PatchMultiple, target);
        return (rw, rh);
    }

    public void Dispose()
    {
        _session?.Dispose();
        _session = null;
    }
}
