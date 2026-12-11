using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;
using WorldEngine.Core.Geodesy;
using WorldEngine.Core.Geometry;
using WorldEngine.Core.Terrain;
using WorldEngine.Core.Providers.USGS;

namespace WorldEngine.Core.Tests
{
internal static class Checkpoint11CTerrainTests
{
    private static int _passed,_total;

    public static int Run()
    {
        PlanningTests();GeoTiffPredictorTests();GeoTiffLzwTests();InterpolationTests();SamplerTests();
        Console.WriteLine("Checkpoint 11C terrain fidelity tests: PASS ("+_passed+"/"+_total+")");
        return _total;
    }

    private static void PlanningTests()
    {
        var provider=new Usgs3DepTerrainProvider();
        MapCoordinateContext sf=Ctx(37.7749,-122.4194,14336,0);
        Usgs3DepTerrainRequestPlan standard=provider.Plan(sf);
        Usgs3DepTerrainRequestPlan high=provider.PlanHighFidelity(sf);
        Usgs3DepTerrainRequestPlan high2=provider.PlanHighFidelity(sf);

        C(standard.FidelityProfile=="target-grid-source/1"&&standard.OversampleFactor==1d&&standard.ExportCompression=="None"&&standard.ResamplingKernel=="bilinear/1","11C standard 11A request profile remains available unchanged");
        C(high.FidelityProfile=="nyquist-2x-source/1"&&Math.Abs(high.OversampleFactor-2d)<1e-12,"11C high-fidelity profile explicitly requests 2x source sampling");
        C(high.ExportCompression=="LZ77"&&high.ResamplingKernel=="bounded-catmull-rom/1","11C high-fidelity profile uses lossless LZ77 and bounded Catmull-Rom");
        C(Math.Abs(high.TargetOutputSpacingMeters-standard.TargetOutputSpacingMeters)<1e-12,"11C fidelity acquisition never changes final CS2 target spacing");
        C(high.NominalGroundPixelSpacingMeters<standard.NominalGroundPixelSpacingMeters*0.60d,"11C high-fidelity source spacing is materially finer than 11A target-grid acquisition");
        C(high.NominalGroundPixelSpacingMeters<high.TargetOutputSpacingMeters*0.60d,"11C source raster is approximately Nyquist 2x relative to final terrain spacing");
        C(high.Width>standard.Width&&high.Height>standard.Height&&high.Width<=Usgs3DepTerrainProvider.HighFidelityMaximumCompositeDimension&&high.Height<=Usgs3DepTerrainProvider.HighFidelityMaximumCompositeDimension,"11C high-fidelity composite grows source detail while remaining bounded");
        C(high.ElevationTiles.Count>standard.ElevationTiles.Count&&high.ElevationTiles.All(x=>x.Width<=Usgs3DepTerrainProvider.ReliableTileDimension&&x.Height<=Usgs3DepTerrainProvider.ReliableTileDimension),"11C high-fidelity acquisition remains deterministic <=2048-pixel tiled requests");
        C(high.ElevationTiles.All(x=>x.Uri.Contains("compression=LZ77",StringComparison.Ordinal)),"11C every high-fidelity USGS TIFF request asks for lossless LZ77");
        C(high.ElevationTiles.All(x=>x.Request.Identity.CanonicalMetadata.Contains("fidelityProfile=nyquist-2x-source/1",StringComparison.Ordinal)),"11C fidelity profile participates in raw request identity");
        // Issue #7: ground without 3DEP data comes back as 0 with no GDAL_NODATA tag (Furano, Japan, imported flat); its catalog is empty.
        using(var empty=new MemoryStream(System.Text.Encoding.UTF8.GetBytes("{\"features\":[]}"))){var none=Usgs3DepTerrainProvider.ParseCatalog(empty);C(none.DatasetIds.Count==0&&none.Sources.Count==0&&none.VerticalDatums.Count==0,"11C an empty 3DEP catalog (no data under the map) parses as no datasets");}
        C(high.ElevationRequest.Identity.RequestKey!=standard.ElevationRequest.Identity.RequestKey,"11C high-fidelity raw cache identity cannot alias legacy 11A terrain tiles");
        C(high.ElevationTiles.Select(x=>x.Request.Identity.RequestKey).SequenceEqual(high2.ElevationTiles.Select(x=>x.Request.Identity.RequestKey)),"11C high-fidelity tile identities are deterministic");

        MapCoordinateContext wide=Ctx(37.7749,-122.4194,28672,0);Usgs3DepTerrainRequestPlan wideHigh=provider.PlanHighFidelity(wide);
        double ratio=wideHigh.TargetOutputSpacingMeters/wideHigh.NominalGroundPixelSpacingMeters;
        C(ratio>1.90d&&ratio<2.10d,"11C 2x fidelity ratio scales with physical map width rather than assuming fixed metres");
        C(wideHigh.Width<=Usgs3DepTerrainProvider.HighFidelityMaximumCompositeDimension&&wideHigh.Height<=Usgs3DepTerrainProvider.HighFidelityMaximumCompositeDimension,"11C source-memory bound is independent of physical map width");
    }


    private static void GeoTiffPredictorTests()
    {
        float[] samples={10.25f,11.5f,13.75f,17.125f,100.5f,101.75f,105.25f,110.875f};
        byte[] tiff=BuildPredictor2StripTiff(4,2,samples);
        TerrainRaster raster;
        using(var ms=new MemoryStream(tiff,false))
            raster=new GeoTiffFloat32Decoder().Decode(ms,Meta(),0d,0d,4d,2d);
        C(raster.Width==4&&raster.Height==2&&Math.Abs(raster[0,0]-samples[0])<1e-6&&Math.Abs(raster[1,3]-samples[7])<1e-6,"11C DEFLATE Predictor=2 reconstructs exact Float32 USGS-style samples");
    }

    private static void GeoTiffLzwTests()
    {
        // Independently encoded by Pillow 12.3.0 TIFF LZW writer from a 32x32
        // IEEE Float32 raster containing sample[i] = i/10. SHA-256 of the TIFF:
        // 6017e78edf5a37178e44a58cccba3173c2245ebc5dfd79e0a3f09c414a9e90b6
        // The 1024-sample stream is large enough to exercise TIFF's 9->10-bit
        // LZW code-width transition rather than only literal-only 9-bit codes.
        string fixtureBase64 =
            "SUkqALwKAACAACBABmsxmD2CkwfJpMpkfQVmD6Bj+GBkfjOMD+Ej8zR0fwJARpmIyKQ2OGZTRcZrOPgBgSJmSVsydzSp5y0AECOgYgQUGECMBMgRUgQIQToz" +
            "CaeswWUCMUNMjmizmkEalkynFOoFmpmCkGalmynHOoHmpoCnIOkIaoImloyppCnJOkJaoJmlpypqCnKOkKaoKmlqyprCnLOkLaoLmlrypsCnMOkMaoMmlsyp" +
            "tCnNOkNaoNmltypuCnOOkOaoOmluypvCnPOkPaoPmlvypgAgwwAkGMAMgwUCEGdkGBAjcpkE7wZgvfswGcIzA7iAAIccI8oJ80KdALdMMccM8oN80OdAPdMQ" +
            "ccQ8oR80SdATdMUccU8oV80WdAXdMYccYuUGbmho6AbOmHDjhy5QduaHjoB86YgOOILlCG5oiOgIzpiQ44kuUJbmiY6AnOmKDjii5QpuaKjoCs6YsOOLLlC2" +
            "5ouOgLzpjA44wuUMbmjI6AzOmNDjjS5Q1uaNjoDc6Y4OOOLlDm5o6OgOzpjw448uUPbmj46A/OmQDmzChhAugQTlEG6ZCObNaGEK6BDOUQ7pkQ5s6oYRLoEU" +
            "5RFumRjmz+hhGugRzlEe6ZIObRKGEi6BJOUSbpko5tJoYSroEs5RLumTDm06hhMugTTlE26ZOObU6GE66BPOUT7plA5tYoYULoFE5RRumUjm12hhSugUzlFO" +
            "6ZUObYqGFS6BVOUVbplY5tnoYVroFc5RXumWDm2yhhYugWTlFm6ZaObcaGFq6BbOUW7plw5t2oYXLoF05RdumXjm3uhheugXzlF+6ZgObgKGGC6BhOUYbpmI" +
            "5uFoYYroGM5RjumZDm4qhhkugZTlGW6ZmObj6GGa6BnOUZ7pmg5uUoYaLoGk5Rpumajm5mhhqugazlGu6ZsObnqGGy6BtOUbbpm45ujoYbroG85RvumcDm6i" +
            "hhwugcTlHG6ZyObraGHK6BzOUc7pnQ5uyoYdLoHU5R1umdjm7ehh2ugdzlHe6Z4ObvKGHi6B5OUebpno5vBoYeroHs5R7umfDm8ahh8ugfTlH26Z+Oby6GH6" +
            "6B/OUf7pgAISO9CgvQowAIhN0ISBAF0QzdagvWt71JMgH1YAAJ13cuAISMAL2nfoEA3XeGgvhowA/aeS4vXAQISC+cjAE9p6aBAV13roL66MAX2nuoEBnXfC" +
            "n3ehmBvafOgQHdd9aC/WjAH9p+KBAh136oL+qMAj2n9oECTrn/kFf+UF2gE3bgUddAggsCCMAVdpA4gQFnXQSILBIjAF3aQYIEBh10HCCwcIwBl2kIiBAadd" +
            "CYgsJiMAbdpCwgQHHXQwILDAjAHXaQ2IEB510OiCw6IwB92kQCjOuBA88ZkRSMAhdpEogQInXROILE4jAI3aRUIECR10WCCxYIwCV2kXiBAmddGIgsYiMAnd" +
            "pGggQKHXRsILGwjAKXaRyIECp10diCx2IwCt2kfCBAsddIAgsgCMAtdpIYgQLnXSKILIojAL3aSQIEDB10lCCyUIwDF2kmiBAyddJ4gsniMAzdpKQgQNHXSo" +
            "ILKgjANXaSuIEDZ10siCyyIwDd2kuCBA4ddLwgsvCMA5dpMIgQOnXTGILMYjAO3aTMIEDx100CCzQIwD12k1iBA+ddNogs2iMu0B+7cIDrpxkFnGRgILtJ0k" +
            "CCE66dpBZ2kYCG7SeZAgiOunuQWe5GAiu0n6QIIzrqAkFoCRgI7tKDkCCQ66hZBaFkYCS7SiJAglOuoqQWipGAlu0o2QIJjrqPkJfKE12lJCBBOddSggtKCM" +
            "BPdpS4gQUHXUyILTIjAUXaU4IEFJ11PCC08IwFN2lQiBBUddUYgtRiMBVdpUwgQVnXVQILVAjAV3aVWIEFh11WiC1aIwFl2lYCBBaddWQgtZCMBbdpWogQXH" +
            "XVuILW4jAXXaV0IEF511eCC14IwF92lfiBBgddYIgtgiMBhdpYggQYnXWMILYwjAY3aWSIEGR11liC2WIwGV2lnCBBmddaAgtoCMBndpaYgQaHXWqILaojAa" +
            "XaWwIEGp11tCC20IwGt2luiBBsddb4gtviMBtdpcQgQbnXXIILcgjAb3aXOIEHB110iC3SIwHF2l2CBBydddwgt3CMBzdpeIgQdHXXmILeYjAdXaXsIEHZ11" +
            "8CC3wIwHd2l9iBB4ddfogt+iMB5dpgAgQenXYEILgQjAe3aYKIEHx12DiC4OIwH12mFCBB+ddhgguGCMB/dph4kD5RAOuxGQzEZBcRkCEC+XFZHcVpkiNisg" +
            "Qgny40I7jQhmNCC40IEIN8uPiO4+IZj4guPiBCEfLkgjuSCGZIILkggQhXy5SI7lJN0RspECEM+XLZHctkMy2QXLZAhDvlzKR3MpDMykFzKQIRD5c3kdzeQz" +
            "N5Bc3kCES+XPJHc8p4iNnkgQiny6CI7oIhmgiC6CIEIt8ujCO6MIZowgujCBCMfLpYjuliGaWILpYgQjXy6gI7qBQURtQECEc+XVJHdUkM1SQXVJAhHvl1mR" +
            "3WZDNZkF1mQISD5dekd16QzXpBdekCEi+XY5HdjqMiNscgQkny7QI7tAhm0CC7QIEJN8u2iO7aIZtogu2iBCUfLuQju5CGbkILuQgQlXy7uI7u5S0Rt3ECEs" +
            "+Xe5Hd7kM3uQXe5AhLvl4CR3gJDOAkF4CQITD5eFkd4WQzhZBeFkCEy+XipHeKqgiNxUgQmny8eI7x4hnHiC8eIEJt8vKCO8oIZyggvKCBCcfLzIjvMiGcyI" +
            "LzIgQnXy88I7zxVURueECE8+XopHeikM6KQXopAhPvl6eR3p5DOnkF6eQIUD5eskd6yQzrJBeskCFC+XsZHexq0iN2MgQony9sI72whnbCC9sIEKN8vdiO92" +
            "IZ3YgvdiBCkfL4AjvgCGeAIL4AgQpXy+KI74pX0RvFECFM+XyZHfJkM8mQXyZAhTvl86R3zpDPOkF86QIVD5fTkd9OQz05BfTkCFS+X2JHfYrIiN7EgQqny+" +
            "6I77ohnuiC+6IEKt8vxCO/EIZ8QgvxCBCsfL84jvziGfOIL84gQrXy/YI79haURvsECFc+X8JHfwkM/CQX8JAhXvl/WR39ZDP1kF/WQIWD5f6kd/qQz+pBf6" +
            "kCFifK/+I6/+W4iM/+IEFkfLAQI7AQIZAQILAQIEFmfLAkI7AkIZAkILAkIEFofLA4I7A4IZA4ILA4IEFqfLBMI7BMXMiNBMIEFsfLBeI7BeIZBeILBeIEFu" +
            "fLByI7ByIZByILByIEFwfLCGI7CGIZCGILCGIEFyfLCaI7CaXgiNCaIEF0fLCsI7CsIZCsILCsIEF2fLDAI7DAIZDAILDAIEF4fLDUI7DUIZDUILDUIEF6fL" +
            "DoI7DoX0iNDoIEF8fLD6I7D6IZD6ILD6IEF+fLEOI7EOIZEOILEOIEGAfLEiI7EiIZEiILEiIEGCfLE2I7E2YIiNE2IEGEfLFII7FIIZFIILFIIEGGfLFcI7" +
            "FcIZFcILFcIEGIfLFwI7FwIZFwILFwIEGKfLGEI7GEYciNGEIEGMfLGWI7GWIZGWILGWIEGOfLGqI7GqIZGqILGqIEGQfLG+I7G+IZG+ILG+IEGSfLHSI7HS" +
            "YwiNHSIEGUfLHkI7HkIZHkILHkIEGWfLH4I7H4IZH4ILH4IEGYfLIMI7IMIZIMICCgAAAQMAAQAAACAAAAABAQMAAQAAACAAAAACAQMAAQAAACAAAAADAQMA" +
            "AQAAAAUAAAAGAQMAAQAAAAEAAAARAQQAAQAAAAgAAAAWAQMAAQAAACAAAAAXAQQAAQAAALQKAAAcAQMAAQAAAAEAAABTAQMAAQAAAAMAAAAAAAAA";
        byte[] tiff=Convert.FromBase64String(fixtureBase64);TerrainRaster raster;
        using(var ms=new MemoryStream(tiff,false))raster=new GeoTiffFloat32Decoder().Decode(ms,Meta(),0d,0d,32d,32d);
        C(raster.Width==32&&raster.Height==32,"11C TIFF compression=5 LZW Float32 fixture decodes");
        C(Math.Abs(raster[0,0]-0f)<1e-7&&Math.Abs(raster[1,0]-3.2f)<1e-5&&Math.Abs(raster[15,31]-51.1f)<1e-4&&Math.Abs(raster[31,31]-102.3f)<1e-4,"11C independent LZW fixture survives code-width growth with exact representative samples");
        bool all=true;for(int r=0;r<32&&all;r++)for(int c=0;c<32;c++){float expected=(r*32+c)/10f;if(Math.Abs(raster[r,c]-expected)>1e-4f){all=false;break;}}
        C(all,"11C independent TIFF LZW decode reconstructs the complete Float32 raster");
    }

    private static void InterpolationTests()
    {
        TerrainSourceMetadata meta=Meta();
        int w=32,h=32;float[] smooth=new float[w*h];
        for(int r=0;r<h;r++)for(int c=0;c<w;c++)smooth[r*w+c]=(float)Smooth(c+0.5d,r+0.5d);
        var raster=new TerrainRaster(w,h,0,0,w,h,smooth,meta);
        double bilinearSq=0d,cubicSq=0d;int count=0;
        for(int yi=0;yi<23;yi++)for(int xi=0;xi<23;xi++)
        {
            double x=2.15d+xi*1.17d,y=2.25d+yi*1.13d;if(x>=29.8d||y>=29.8d)continue;
            double truth=Smooth(x,y),b=raster.SampleBilinear(x,h-y),c=raster.SampleBoundedCatmullRom(x,h-y);
            bilinearSq+=(b-truth)*(b-truth);cubicSq+=(c-truth)*(c-truth);count++;
        }
        double bilinearRmse=Math.Sqrt(bilinearSq/count),cubicRmse=Math.Sqrt(cubicSq/count);
        C(cubicRmse<bilinearRmse*0.55d,"11C bounded Catmull-Rom materially reduces smooth-surface interpolation RMSE versus bilinear");

        float[] plane=new float[w*h];for(int r=0;r<h;r++)for(int c=0;c<w;c++)plane[r*w+c]=(float)(2d*(c+0.5d)+3d*(h-(r+0.5d))+7d);var planeRaster=new TerrainRaster(w,h,0,0,w,h,plane,meta);
        double px=13.37d,py=17.21d;double expected=2d*px+3d*py+7d;C(Math.Abs(planeRaster.SampleBoundedCatmullRom(px,py)-expected)<1e-4,"11C bounded Catmull-Rom preserves planar terrain exactly within float precision");

        float[] step=new float[w*h];for(int r=0;r<h;r++)for(int c=0;c<w;c++)step[r*w+c]=c<16?0f:100f;var stepRaster=new TerrainRaster(w,h,0,0,w,h,step,meta);float stepSample=stepRaster.SampleBoundedCatmullRom(15.9d,16.0d);
        C(stepSample>=0f&&stepSample<=100f,"11C bounded cubic terrain kernel cannot overshoot local source extrema");
        C(Math.Abs(raster.SampleBoundedCatmullRom(0.25d,15d)-raster.SampleBilinear(0.25d,15d))<1e-6,"11C bounded cubic safely falls back to bilinear at raster borders");

        float[] hole=(float[])smooth.Clone();hole[15*w+15]=float.NaN;var holeRaster=new TerrainRaster(w,h,0,0,w,h,hole,meta);float noData=holeRaster.SampleBoundedCatmullRom(15.5d,h-15.5d);
        C(float.IsNaN(noData),"11C cubic kernel does not interpolate through unresolved NoData");
    }

    private static void SamplerTests()
    {
        MapCoordinateContext c=Ctx(37.7749,-122.4194,2000,0);TerrainRaster source=PlaneRaster(c,96,96);
        TerrainSamplingResult legacy=new TerrainSampler().Sample(c,source,65,65,2,CancellationToken.None);
        TerrainSamplingResult fidelity=new TerrainSampler().Sample(c,source,65,65,2,TerrainResamplingKernel.BoundedCatmullRom,CancellationToken.None);
        C(legacy.ResamplingKernel==TerrainResamplingKernel.Bilinear,"11C default TerrainSampler contract remains bilinear for prior checkpoints");
        C(fidelity.ResamplingKernel==TerrainResamplingKernel.BoundedCatmullRom,"11C high-fidelity TerrainSampler records bounded Catmull-Rom policy");
        // 2026-11-10: grid spacing is in CS2 metres (the conditioner/grade/water consumers require it); the earlier pin of the
        // real-world spacing 2000/64 made every scaled-width import fail in hydrology conditioning.
        C(fidelity.Grid.Width==65&&fidelity.Grid.Height==65&&Math.Abs(fidelity.Grid.GridSpacingMeters-14336d/64d)<1e-12,"11C high-fidelity resampling changes kernel, not canonical target geometry (CS2-metre spacing)");
        C(fidelity.UnresolvedNoDataCount==0,"11C high-fidelity sampling retains fail-closed zero-unresolved-NoData contract");
    }


    private static byte[] BuildPredictor2StripTiff(int width,int height,float[] samples)
    {
        if(samples==null||samples.Length!=width*height)throw new ArgumentException("sample count",nameof(samples));
        byte[] predicted=EncodeHorizontalPredictor2(samples,width,height);
        byte[] stored=Zlib(predicted);
        const ushort entries=11;
        int ifdOffset=8,ifdBytes=2+entries*12+4,dataOffset=ifdOffset+ifdBytes;
        using(var ms=new MemoryStream())using(var bw=new BinaryWriter(ms,Encoding.ASCII,true))
        {
            bw.Write((byte)'I');bw.Write((byte)'I');W16(bw,42);W32(bw,(uint)ifdOffset);ms.Position=ifdOffset;W16(bw,entries);
            ELong(bw,256,(uint)width);ELong(bw,257,(uint)height);EShort(bw,258,32);EShort(bw,259,8);EOffset(bw,273,4,1,(uint)dataOffset);
            EShort(bw,277,1);ELong(bw,278,(uint)height);ELong(bw,279,(uint)stored.Length);EShort(bw,284,1);EShort(bw,317,2);EShort(bw,339,3);W32(bw,0);
            ms.Position=dataOffset;bw.Write(stored);return ms.ToArray();
        }
    }

    private static byte[] EncodeHorizontalPredictor2(float[] samples,int width,int height)
    {
        byte[] encoded=new byte[samples.Length*4];
        for(int row=0;row<height;row++)
        {
            uint previous=0;
            for(int col=0;col<width;col++)
            {
                byte[] raw=BitConverter.GetBytes(samples[row*width+col]);if(!BitConverter.IsLittleEndian)Array.Reverse(raw);
                uint current=(uint)(raw[0]|raw[1]<<8|raw[2]<<16|raw[3]<<24);
                uint delta=col==0?current:unchecked(current-previous);previous=current;int o=(row*width+col)*4;encoded[o]=(byte)delta;encoded[o+1]=(byte)(delta>>8);encoded[o+2]=(byte)(delta>>16);encoded[o+3]=(byte)(delta>>24);
            }
        }
        return encoded;
    }

    private static byte[] Zlib(byte[] data){using(var output=new MemoryStream()){using(var zs=new ZLibStream(output,CompressionLevel.Optimal,true))zs.Write(data,0,data.Length);return output.ToArray();}}
    private static void ELong(BinaryWriter w,ushort tag,uint value)=>EOffset(w,tag,4,1,value);
    private static void EShort(BinaryWriter w,ushort tag,ushort value){W16(w,tag);W16(w,3);W32(w,1);W16(w,value);W16(w,0);}
    private static void EOffset(BinaryWriter w,ushort tag,ushort type,uint count,uint value){W16(w,tag);W16(w,type);W32(w,count);W32(w,value);}
    private static void W16(BinaryWriter w,ushort v){w.Write((byte)v);w.Write((byte)(v>>8));}
    private static void W32(BinaryWriter w,uint v){w.Write((byte)v);w.Write((byte)(v>>8));w.Write((byte)(v>>16));w.Write((byte)(v>>24));}

    private static double Smooth(double x,double y)=>20d*Math.Sin(x*0.19d)+10d*Math.Cos(y*0.17d)+3d*Math.Sin((x+y)*0.11d);
    private static TerrainSourceMetadata Meta()=>new TerrainSourceMetadata("fixture","fixture","1",TerrainSourceCrs.Epsg3857,"NAVD88","metres",1d,"fixture");
    private static MapCoordinateContext Ctx(double lat,double lon,double width,double rotation)=>new MapCoordinateContext(new Wgs84Coordinate(lat,lon),new MapGeometryProfile(width,width,14336d,14336d),rotation);
    private static TerrainRaster PlaneRaster(MapCoordinateContext c,int width,int height)
    {
        Wgs84Coordinate sw=c.CS2ToReal(new Cs2HorizontalCoordinate(-c.GeometryProfile.Cs2WidthMeters/2d,-c.GeometryProfile.Cs2HeightMeters/2d));Wgs84Coordinate ne=c.CS2ToReal(new Cs2HorizontalCoordinate(c.GeometryProfile.Cs2WidthMeters/2d,c.GeometryProfile.Cs2HeightMeters/2d));ProjectedCoordinate a=WebMercator.Forward(sw),b=WebMercator.Forward(ne);double west=Math.Min(a.X,b.X)-500,east=Math.Max(a.X,b.X)+500,south=Math.Min(a.Y,b.Y)-500,north=Math.Max(a.Y,b.Y)+500;float[] v=new float[width*height];for(int r=0;r<height;r++)for(int col=0;col<width;col++){double x=west+(col+0.5d)/width*(east-west),y=north-(r+0.5d)/height*(north-south);v[r*width+col]=(float)(100d+0.001d*x+0.0015d*y);}return new TerrainRaster(width,height,west,south,east,north,v,Meta());
    }

    private static void C(bool ok,string name){_total++;if(!ok)throw new InvalidOperationException("FAIL  "+name);_passed++;Console.WriteLine("PASS  "+name);}
}
}
