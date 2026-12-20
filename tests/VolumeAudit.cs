using System.Buffers.Binary;
using System.IO;
using MirrorFlux.Services.Vgm;

internal static class VolumeAudit
{
    private static readonly (int Field, int Type, string Name)[] Clocks = ((int, int, string)[])typeof(IndependentVgmProgram).GetField("Clocks", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!.GetValue(null)!;
    // VGM reference default volume units; these are not native-core amplitude gains.
    private static readonly ushort[] Defaults = [
        0x80,0x200,0x100,0x100,0x180,0xb0,0x100,0x80,
        0x80,0x100,0x100,0x100,0x100,0x100,0x100,0x98,
        0x80,0xe0,0x100,0xc0,0x100,0x40,0x11e,0x1c0,
        0x100,0xa0,0x100,0x100,0x100,0x100,0x100,0x100,
        0x20,0x100,0x100,0x100,0x40,0x20,0x100,0x40,
        0x280,0x100,0x100,0x100,0x100,0x100,0x200,0x40];
    private static IndependentVgmProgram Score(int field, bool dual, params (byte Type, byte Instance, ushort Volume)[] values)
    {
        byte[] data = new byte[324]; "Vgm "u8.CopyTo(data);
        void Put(int offset,uint value)=>BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(offset),value);
        Put(4,320);Put(8,0x172);Put(0x34,320-0x34);Put(field,4000000u|(dual?0x40000000u:0)); data[0xd6]=72;
        if(values.Length>0)
        {
            Put(0xbc,256-0xbc);Put(256,12);Put(264,4);data[268]=(byte)values.Length;
            for(int i=0;i<values.Length;i++)
            {var v=values[i];int at=269+i*4;data[at]=v.Type;data[at+1]=v.Instance;BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(at+2),v.Volume);}
        }
        data[320]=0x61;data[321]=0xff;data[322]=0x7f;data[323]=0x66;
        return IndependentVgmProgram.Parse(VgmFile.Load(data)!);
    }
    internal static void Run(string directory)
    {
        Directory.CreateDirectory(directory);
        var lines=new List<string>{"type,name,absolute_unity_factor,relative_unity_factor,dual_default_first,dual_default_second"};
        int absoluteIssues=0,relativeIssues=0,dualIssues=0;
        foreach(var (field,type,name) in Clocks)
        {
            var abs=Score(field,false,((byte)type,0,Defaults[type])).Devices.Single();
            var rel=Score(field,false,((byte)type,0,0x8100)).Devices.Single();
            var dual=Score(field,true).Devices;
            if(Math.Abs(abs.Volume-1)>.00001)absoluteIssues++;
            if(Math.Abs(rel.Volume-1)>.00001)relativeIssues++;
            if(dual.Any(d=>Math.Abs(d.Volume-.5)>.00001))dualIssues++;
            lines.Add($"{type:X2},{name},{abs.Volume:F6},{rel.Volume:F6},{dual[0].Volume:F6},{dual[1].Volume:F6}");
        }
        File.WriteAllLines(Path.Combine(directory,"vgm-volume-matrix.csv"),lines);
        Console.WriteLine($"VGM volume audit: 48 main slots; absolute unity mismatches={absoluteIssues}, relative unity mismatches={relativeIssues}, dual defaults without half-volume={dualIssues}");
        foreach(int type in new[]{6,7,8})
        {
            int field=Clocks.Single(c=>c.Type==type).Field;
            foreach(byte instance in new byte[]{0,1})
            {
                var p=Score(field,instance==1,((byte)(type|128),instance,0x8100));
                Console.WriteLine($"SSG relative unity {type:X2} instance={instance}: multiplier={p.Devices[instance].SsgVolume}");
            }
        }
        int passed=0,failed=0;
        using(var log=new StreamWriter(Path.Combine(directory,"opn-reference-matrix.txt")))
        {
            OpnMixRegression.Run((ok,name)=>{if(ok)passed++;else failed++;log.WriteLine((ok?"PASS ":"FAIL ")+name);});
        }
        Console.WriteLine($"OPN rendered legacy amplitude fixtures: pass={passed}, fail={failed}");
        int checks=0;
        void Verify(bool ok,string name){if(!ok)throw new Exception(name);checks++;}
        S98Regression.Run(Verify);MdxRegression.Run(Verify);GmeAudioRegression.Run(Verify);MusicRegression.Run(Verify);
        Console.WriteLine($"S98/MDX/GME/common master gain regression checks passed={checks}");
    }
}
