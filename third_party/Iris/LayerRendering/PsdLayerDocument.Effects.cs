namespace LayerRendering;

public sealed partial class PsdLayerDocument
{
    private static void ReadLegacyEffects(Node node, byte[] bytes)
    {
        using var stream=new MemoryStream(bytes);var r=new Reader(stream);
        if(r.U16()!=0)throw new NotSupportedException("旧形式効果のバージョンが未対応です。");
        int count=r.U16();bool master=true;
        var effects = new List<(string Key, byte[] Data)>();
        for(int i=0;i<count;i++)
        {
            if(r.Text(4)!="8BIM")throw new InvalidDataException("旧形式効果の署名が不正です。");
            string key=r.Text(4);var data=r.Bytes(checked((int)r.U32()));
            int offset=key switch {"cmnS"=>4,"dsdw" or "isdw"=>38,"oglw" or "iglw"=>30,"bevl"=>55,"sofi"=>20,_=>throw new NotSupportedException("旧形式効果が未対応です: "+key)};
            if(data.Length<=offset)throw new InvalidDataException("旧形式効果の長さが不正です。");
            if(key=="cmnS")master=data[offset]!=0;else if(data[offset]!=0) effects.Add((key,data));
        }
        if (!master) return;
        foreach (var (key, data) in effects)
        {
            if (key is "dsdw" or "isdw")
            {
                if(data.Length<41 || AU16(data,20)!=0 || !data.AsSpan(30,4).SequenceEqual("8BIM"u8))
                    throw new InvalidDataException("旧形式のシャドウデータが不正です。");
                double Fixed(int p) => System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(p))/65536d;
                string mode=System.Text.Encoding.ASCII.GetString(data,34,4);
                double blur=Fixed(4),distance=Fixed(16);
                if(!SupportedBlend(mode) || blur is <0 or >1000 || distance is <0 or >10000)
                    throw new NotSupportedException("旧形式シャドウの設定が範囲外です。");
                var shadow=new Shadow(data[22],data[24],data[26],data[40],mode,Fixed(12),data[39]!=0,distance,blur,Fixed(8),true);
                if(key=="dsdw") node.Shadows.Add(shadow); else node.InnerEffects.Add(shadow);
                continue;
            }
            if (key != "oglw") throw new NotSupportedException("旧形式効果が未対応です: " + key);
            if (data.Length < 32 || AU16(data,12) != 0 || !data.AsSpan(22,4).SequenceEqual("8BIM"u8))
                throw new InvalidDataException("旧形式の光彩データが不正です。");
            string blend = System.Text.Encoding.ASCII.GetString(data,26,4);
            if (!SupportedBlend(blend)) throw new NotSupportedException("光彩の描画モードが未対応です: " + blend);
            double size = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(4)) / 65536d;
            if (size > 1000) throw new NotSupportedException("光彩の寸法が上限を超えています。");
            node.Shadows.Add(new Shadow(data[14],data[16],data[18],data[31],blend,0,false,0,size,0,true,Glow:true));
        }
    }
    private sealed record Overlay(byte R, byte G, byte B, int Opacity, string Blend);
    private static string EffectBlendMode(Dictionary<string,object> effect)
    {
        string value=effect.GetValueOrDefault("Md  ") as string ?? "Nrml";
        return value switch {
            "Nrml" or "normal"=>"norm", "Dslv" or "dissolve"=>"diss", "Mltp" or "multiply"=>"mul ", "Scrn" or "screen"=>"scrn", "Ovrl" or "overlay"=>"over",
            "Drkn" or "darken"=>"dark", "Lghn" or "lighten"=>"lite", "Dfrn" or "difference"=>"diff",
            "CBrn" or "colorBurn"=>"idiv", "linearBurn"=>"lbrn", "darkerColor"=>"dkCl", "lighterColor"=>"lgCl",
            "SftL" or "softLight"=>"sLit", "HrdL" or "hardLight"=>"hLit", "vividLight"=>"vLit", "linearLight"=>"lLit", "pinLight"=>"pLit", "hardMix"=>"hMix",
            "Xclu" or "exclusion"=>"smud", "blendSubtraction" or "subtract"=>"fsub", "blendDivide" or "divide"=>"fdiv",
            "H   " or "hue"=>"hue ", "Strt" or "saturation"=>"sat ", "Clr " or "color"=>"colr", "Lmns" or "luminosity"=>"lum ",
            "linearDodge"=>"lddg", "CDdg" or "colorDodge"=>"div ", _=>throw new NotSupportedException("効果の描画モードは検証中です: "+value)
        };
    }
    private static void ReadEffects(Node node, byte[] bytes)
    {
        var descriptor = PsdDescriptor.ReadEffects(bytes);
        if (descriptor.TryGetValue("masterFXSwitch", out var master) && master is false) return;
        void Add(string key, Dictionary<string, object> effect)
        {
            if (effect.GetValueOrDefault("enab") is false) return;
            if (key is "DrSh" or "dropShadow" or "dropShadowMulti")
            {
                var shadow = ReadShadow(effect);
                node.Shadows.Add(shadow);
                return;
            }
            if (key is "IrSh" or "innerShadow" or "innerShadowMulti")
            {
                var inner=ReadShadow(effect);node.InnerEffects.Add(inner);return;
            }
            if (key is "OrGl" or "outerGlow" or "IrGl" or "innerGlow")
            {
                var glow=ReadGlow(effect);glow=glow with { Distance=0 };
                if(key is "IrGl" or "innerGlow")node.InnerEffects.Add(glow);else node.Shadows.Add(glow);return;
            }
            if(key is "ebbl" or "bevelEmboss") { var bevel=ReadBevel(effect);node.Bevel=bevel;return; }
            if (key is "ChFX" or "chromeFX")
            {
                var settings=new Dictionary<string,object>(effect);
                if(effect.TryGetValue("MpgS",out var contour))settings["TrnS"]=contour;
                var satin=ReadShadow(settings);node.Satins.Add(new(satin,effect.GetValueOrDefault("Invr") is true));return;
            }
            if (key is "FrFX" or "frameFX" or "frameFXMulti") { var stroke=ReadStroke(effect);node.Strokes.Add(stroke);return; }
            if (key is "patternFill") { node.Patterns.Add(ReadPattern(effect)); return; }
            if (key is "GrFl" or "gradientFill" or "gradientFillMulti") { node.Gradients.Add(ReadGradient(effect)); return; }
            if (key is not ("SoFi" or "solidFill" or "solidFillMulti")) throw new NotSupportedException("レイヤー効果が未対応です: " + key);
            string mode = EffectBlendMode(effect);
            if (effect.GetValueOrDefault("Clr ") is not Dictionary<string, object> color || !color.ContainsKey("Rd  ")) throw new NotSupportedException("RGB以外のカラーオーバーレイは未対応です。");
            byte Component(string name) => (byte)Math.Clamp((int)Math.Round(Convert.ToDouble(color[name])), 0, 255);
            int opacity = (int)Math.Round(Convert.ToDouble(effect.GetValueOrDefault("Opct") ?? 100d) * 255 / 100);
            node.Overlays.Add(new(Component("Rd  "), Component("Grn "), Component("Bl  "), Math.Clamp(opacity, 0, 255), mode));
        }
        foreach (var (key, value) in descriptor)
        {
            if (key is "Scl " or "scale" or "masterFXSwitch" or "present" or "showInDialog" or "numModifyingFX") continue;
            if (value is Dictionary<string, object> effect) Add(key, effect);
            else if (value is List<object> list)
            {
                foreach (var item in list)
                    if (item is Dictionary<string, object> entry) Add(key, entry);
                    else throw new NotSupportedException("レイヤー効果リストの形式が未対応です: " + key);
            }
            else throw new NotSupportedException("レイヤー効果の設定が未対応です: " + key);
        }
    }
    private static bool HasShapePixel(Surface surface,int p)=>surface.FillShapeAlpha is null?surface.Pixels[p+3]!=0:surface.FillShapeAlpha[p/4]!=0;
    private static void CompositeInterior(Surface surface,int p,ReadOnlySpan<byte> color,int opacity,string mode)
    {
        if(mode=="diss") { if(DissolveThreshold(surface.X+p/4%surface.W,surface.Y+p/4/surface.W)>=opacity)return;opacity=255; }
        int alpha=surface.FillShapeAlpha is null?255:surface.Pixels[p+3];
        long divisor=(long)opacity*255+(long)(255-opacity)*alpha;
        if(divisor==0)return;
        Span<byte> blended=stackalloc byte[3];BlendRgb(surface.Pixels.AsSpan(p,3),color,blended,mode);
        for(int c=0;c<3;c++)
        {
            int old=surface.Pixels[p+c],blend=blended[c];
            long numerator=(long)(255-opacity)*alpha*old+(long)opacity*((255-alpha)*color[c]+alpha*blend);
            surface.Pixels[p+c]=(byte)Math.Clamp((numerator+divisor/2)/divisor,0,255);
        }
        if(surface.FillShapeAlpha is not null)surface.Pixels[p+3]=(byte)(opacity+Mul(alpha,255-opacity));
    }
    private static void ApplyOverlay(Overlay overlay, Surface target, CancellationToken token)
    {
        byte[] color = [overlay.R, overlay.G, overlay.B];
        for (int y = 0; y < target.H; y++)
        {
            token.ThrowIfCancellationRequested();
            for (int x = 0; x < target.W; x++)
            {
                int p = (y * target.W + x) * 4;
                if (!HasShapePixel(target,p)) continue;
                CompositeInterior(target,p,color,overlay.Opacity,overlay.Blend);
            }
        }
    }
}
