using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;
using WorldEngine.Core.Terrain;

namespace WorldEngine.Core.Providers.USGS
{
    /// <summary>
    /// Fail-closed classic GeoTIFF decoder for the one-band IEEE F32 terrain
    /// contracts used by USGS 3DEP and the public Copernicus DEM COG mirror.
    /// The Spain MDT05 caller also accepts signed Int16 elevation with no predictor.
    /// Supported compression is none, TIFF LZW, or DEFLATE. Horizontal Predictor=2 is
    /// supported for lossless Float32 USGS/ArcGIS TIFF exports, and floating-
    /// point Predictor=3 is implemented for Copernicus COGs. It intentionally
    /// is not a general GIS TIFF implementation.
    /// </summary>
    public sealed class GeoTiffFloat32Decoder
    {
        private sealed class Entry{public ushort Type;public uint Count;public uint ValueOffset;public long InlinePosition;}

        public TerrainRaster Decode(Stream stream,TerrainSourceMetadata metadata,double fallbackWest,double fallbackSouth,double fallbackEast,double fallbackNorth)
            => Decode(stream, metadata, fallbackWest, fallbackSouth, fallbackEast, fallbackNorth, int.MaxValue);

        internal TerrainRaster Decode(Stream stream,TerrainSourceMetadata metadata,double fallbackWest,double fallbackSouth,double fallbackEast,double fallbackNorth,int maximumSize,
            Predicate<float>? isMissing = null, bool allowSignedInt16 = false)
        {
            if(stream==null||!stream.CanRead||!stream.CanSeek)throw new ArgumentException("A readable seekable TIFF stream is required.",nameof(stream));if(metadata==null)throw new ArgumentNullException(nameof(metadata));
            BinaryReader br=new BinaryReader(stream,Encoding.ASCII,true);stream.Position=0;byte b0=br.ReadByte(),b1=br.ReadByte();bool little=b0==(byte)'I'&&b1==(byte)'I';bool big=b0==(byte)'M'&&b1==(byte)'M';if(!little&&!big)throw new InvalidDataException("Invalid TIFF byte order marker.");
            if(ReadU16(br,little)!=42)throw new InvalidDataException("Only classic TIFF (magic 42) is supported for World Engine terrain.");uint ifd=ReadU32(br,little);if(ifd==0||ifd>=stream.Length)throw new InvalidDataException("Invalid TIFF IFD offset.");stream.Position=ifd;ushort count=ReadU16(br,little);var entries=new Dictionary<ushort,Entry>();
            for(int i=0;i<count;i++){ushort tag=ReadU16(br,little),type=ReadU16(br,little);uint n=ReadU32(br,little);long inline=stream.Position;uint vo=ReadU32(br,little);entries[tag]=new Entry{Type=type,Count=n,ValueOffset=vo,InlinePosition=inline};}
            int width=checked((int)UInt(entries,br,little,256)[0]),height=checked((int)UInt(entries,br,little,257)[0]);if(width<2||height<2||width>maximumSize||height>maximumSize)throw new InvalidDataException("TIFF dimensions are invalid.");
            uint[] bits = UInt(entries, br, little, 258);
            uint sampleFormat = entries.ContainsKey(339) ? UInt(entries, br, little, 339)[0] : 1;
            bool signedInt16 = allowSignedInt16 && sampleFormat == 2 && bits.Length == 1 && bits[0] == 16;
            if (!signedInt16 && (sampleFormat != 3 || bits.Length != 1 || bits[0] != 32))
                throw new NotSupportedException("Unsupported elevation TIFF sample format.");
            int bytesPerSample = signedInt16 ? 2 : 4;
            uint compression=UInt(entries,br,little,259)[0];if(compression!=1&&compression!=5&&compression!=8&&compression!=32946)throw new NotSupportedException("Unsupported terrain TIFF compression: "+compression.ToString(CultureInfo.InvariantCulture));
            uint predictor=entries.ContainsKey(317)?UInt(entries,br,little,317)[0]:1;if(predictor!=1&&predictor!=2&&predictor!=3)throw new NotSupportedException("Unsupported terrain TIFF predictor: "+predictor.ToString(CultureInfo.InvariantCulture));if(predictor==3&&compression==1)throw new NotSupportedException("Floating-point TIFF predictor without DEFLATE is not an accepted World Engine provider contract.");if(predictor==3&&!little)throw new NotSupportedException("Big-endian floating Predictor=3 TIFF is outside the validated Copernicus provider contract.");
            if (signedInt16 && predictor != 1) throw new NotSupportedException("Unsupported signed Int16 elevation TIFF predictor.");
            uint samplesPerPixel=entries.ContainsKey(277)?UInt(entries,br,little,277)[0]:1;if(samplesPerPixel!=1)throw new NotSupportedException("WorldEngine terrain supports one-band elevation TIFF only.");uint orientation=entries.ContainsKey(274)?UInt(entries,br,little,274)[0]:1;if(orientation!=1)throw new NotSupportedException("Only top-left TIFF orientation is supported.");uint planar=entries.ContainsKey(284)?UInt(entries,br,little,284)[0]:1;if(planar!=1)throw new NotSupportedException("Planar separate TIFF is unsupported.");
            int epsg=ReadEpsg(entries,br,little,metadata.Crs);TerrainSourceCrs crs=epsg==3857?TerrainSourceCrs.Epsg3857:epsg==4326?TerrainSourceCrs.Epsg4326:throw new NotSupportedException("Unsupported source CRS EPSG:"+epsg.ToString(CultureInfo.InvariantCulture));if(crs!=metadata.Crs)throw new InvalidDataException("TIFF CRS does not match requested source metadata.");
            float noData=float.NaN;if(entries.ContainsKey(42113)){string text=Ascii(entries,br,42113).Trim('\0',' ','\r','\n');if(!string.Equals(text,"nan",StringComparison.OrdinalIgnoreCase)&&!float.TryParse(text,NumberStyles.Float,CultureInfo.InvariantCulture,out noData))throw new InvalidDataException("Invalid GDAL_NODATA value.");}
            float[] values = new float[checked(width * height)];
            if (entries.ContainsKey(324))
                ReadTiles(entries, br, little, width, height, values, noData, compression, predictor, bytesPerSample, isMissing);
            else ReadStrips(entries, br, little, width, height, values, noData, compression, predictor, bytesPerSample, isMissing);
            double west=fallbackWest,south=fallbackSouth,east=fallbackEast,north=fallbackNorth;string geoSource="request-envelope-fallback";
            if(entries.ContainsKey(33550)&&entries.ContainsKey(33922))
            {
                double[] scale=Double(entries,br,little,33550),tie=Double(entries,br,little,33922);if(scale.Length<2||tie.Length<6||scale[0]<=0||scale[1]<=0)throw new InvalidDataException("Invalid GeoTIFF pixel scale/tiepoint.");double tieI=tie[0],tieJ=tie[1],tieX=tie[3],tieY=tie[4];bool pixelIsPoint=ReadRasterType(entries,br,little)==2;
                west=tieX-tieI*scale[0];north=tieY+tieJ*scale[1];if(pixelIsPoint){west-=scale[0]*0.5d;north+=scale[1]*0.5d;}east=west+width*scale[0];south=north-height*scale[1];geoSource=pixelIsPoint?"GeoTIFF ModelPixelScale/ModelTiepoint PixelIsPoint":"GeoTIFF ModelPixelScale/ModelTiepoint PixelIsArea";
            }
            else if (entries.ContainsKey(34264))
            {
                // EMODnet supplies an axis-aligned ModelTransformation in place of a scale and tiepoint.
                double[] transform = Double(entries, br, little, 34264);
                if (transform.Length != 16 || !(transform[0] > 0d) || !(transform[5] < 0d)
                    || transform[1] != 0d || transform[4] != 0d || transform[12] != 0d || transform[13] != 0d || transform[15] != 1d)
                    throw new NotSupportedException("Only north-up GeoTIFF ModelTransformation grids are supported.");
                west = transform[3];
                north = transform[7];
                if (ReadRasterType(entries, br, little) == 2)
                {
                    west -= transform[0] * 0.5d;
                    north -= transform[5] * 0.5d;
                }
                east = west + width * transform[0];
                south = north + height * transform[5];
                geoSource = "GeoTIFF ModelTransformation";
            }
            var actual=new TerrainSourceMetadata(metadata.ProviderId,metadata.DatasetId,metadata.DatasetVersion,crs,metadata.VerticalReference,metadata.Units,metadata.NominalResolutionMeters,geoSource);return TerrainRaster.AdoptOwnedBuffer(width,height,west,south,east,north,values,actual);
        }

        private static void ReadStrips(Dictionary<ushort,Entry> e,BinaryReader br,bool little,int width,int height,float[] values,float noData,uint compression,uint predictor,
            int bytesPerSample, Predicate<float>? isMissing)
        {
            if(!e.ContainsKey(273)||!e.ContainsKey(279))throw new InvalidDataException("TIFF has neither valid strips nor tiles.");uint[] offsets=UInt(e,br,little,273),counts=UInt(e,br,little,279);uint rowsPer=e.ContainsKey(278)?UInt(e,br,little,278)[0]:(uint)height;if(offsets.Length!=counts.Length)throw new InvalidDataException("Strip offsets/counts mismatch.");int outRow=0;
            for(int s=0;s<offsets.Length;s++)
            {
                int rows=Math.Min((int)rowsPer,height-outRow),samples=checked(rows*width),expected=checked(samples * bytesPerSample);byte[] decoded=ReadBlock(br,offsets[s],counts[s],expected,compression);if(predictor==3)UndoFloatingPredictor(decoded,width,rows);else if(predictor==2)UndoHorizontalPredictor32(decoded,width,rows,little);
                bool dataLittleEndian = predictor == 3 ? BitConverter.IsLittleEndian : little;
                for (int i = 0; i < samples; i++)
                    values[outRow * width + i] = ReadSample(decoded, i * bytesPerSample, bytesPerSample, dataLittleEndian, noData, isMissing);
                outRow += rows;
            }
            if(outRow!=height)throw new InvalidDataException("TIFF strips did not cover the raster.");
        }

        private static void ReadTiles(Dictionary<ushort,Entry> e,BinaryReader br,bool little,int width,int height,float[] values,float noData,uint compression,uint predictor,
            int bytesPerSample, Predicate<float>? isMissing)
        {
            if(!e.ContainsKey(322)||!e.ContainsKey(323)||!e.ContainsKey(325))throw new InvalidDataException("Incomplete TIFF tile metadata.");int tw=checked((int)UInt(e,br,little,322)[0]),th=checked((int)UInt(e,br,little,323)[0]);if(tw<=0||th<=0)throw new InvalidDataException("Invalid TIFF tile dimensions.");uint[] offsets=UInt(e,br,little,324),counts=UInt(e,br,little,325);int across=(width+tw-1)/tw,down=(height+th-1)/th;if(offsets.Length!=across*down||counts.Length!=offsets.Length)throw new InvalidDataException("TIFF tile count mismatch.");int tile=0;
            for(int ty=0;ty<down;ty++)for(int tx=0;tx<across;tx++,tile++)
            {
                // Regional downloads can omit empty tiles (zero offset and byte count).
                bool empty = isMissing != null && offsets[tile] == 0 && counts[tile] == 0;
                byte[]? decoded = empty ? null : ReadBlock(br, offsets[tile], counts[tile], checked(tw * th * bytesPerSample), compression);
                if (decoded != null)
                {
                    if (predictor == 3) UndoFloatingPredictor(decoded, tw, th);
                    else if (predictor == 2) UndoHorizontalPredictor32(decoded, tw, th, little);
                }
                bool dataLittleEndian = predictor == 3 ? BitConverter.IsLittleEndian : little;
                int tileWidth = Math.Min(tw, width - tx * tw);
                int tileHeight = Math.Min(th, height - ty * th);
                for (int y = 0; y < tileHeight; y++)
                for (int x = 0; x < tileWidth; x++)
                {
                    int destination = (ty * th + y) * width + tx * tw + x;
                    values[destination] = decoded == null ? float.NaN
                        : ReadSample(decoded, (y * tw + x) * bytesPerSample, bytesPerSample, dataLittleEndian, noData, isMissing);
                }
            }
        }

        private static byte[] ReadBlock(BinaryReader br,uint offset,uint byteCount,int expected,uint compression)
        {
            if(offset>=br.BaseStream.Length||byteCount==0||offset+(long)byteCount>br.BaseStream.Length)throw new InvalidDataException("TIFF block offset/count is outside the stream.");br.BaseStream.Position=offset;byte[] stored=br.ReadBytes(checked((int)byteCount));if(stored.Length!=(int)byteCount)throw new EndOfStreamException();
            if(compression==1){if(stored.Length<expected)throw new InvalidDataException("Uncompressed TIFF block is shorter than declared samples.");if(stored.Length==expected)return stored;byte[] exact=new byte[expected];Buffer.BlockCopy(stored,0,exact,0,expected);return exact;}
            if(compression==5)return DecodeTiffLzw(stored,expected);
            byte[] inflated=Inflate(stored,expected);if(inflated.Length!=expected)throw new InvalidDataException("DEFLATE TIFF block decoded to "+inflated.Length.ToString(CultureInfo.InvariantCulture)+" bytes; expected "+expected.ToString(CultureInfo.InvariantCulture)+".");return inflated;
        }

        private static byte[] DecodeTiffLzw(byte[] stored,int expected)
        {
            const int ClearCode=256,EoiCode=257,FirstCode=258,TableSize=4096;
            if(stored==null||stored.Length==0)throw new InvalidDataException("TIFF LZW block is empty.");
            if(expected<0)throw new ArgumentOutOfRangeException(nameof(expected));
            int[] prefix=new int[TableSize];byte[] suffix=new byte[TableSize],first=new byte[TableSize],stack=new byte[TableSize+1];
            for(int i=0;i<256;i++){prefix[i]=-1;suffix[i]=(byte)i;first[i]=(byte)i;}
            byte[] output=new byte[expected];int outputCount=0,nextCode=FirstCode,codeWidth=9,previous=-1,inputIndex=0,bitCount=0;uint bitBuffer=0;bool sawClear=false,sawEoi=false;
            while(TryReadTiffLzwCode(stored,ref inputIndex,ref bitBuffer,ref bitCount,codeWidth,out int code))
            {
                if(code==ClearCode){nextCode=FirstCode;codeWidth=9;previous=-1;sawClear=true;continue;}
                if(code==EoiCode){sawEoi=true;break;}
                if(!sawClear)throw new InvalidDataException("TIFF LZW block did not begin with a ClearCode.");
                if(previous<0)
                {
                    if(code<0||code>255)throw new InvalidDataException("TIFF LZW first code after ClearCode is invalid.");
                    WriteLzwByte(output,ref outputCount,(byte)code);previous=code;continue;
                }

                byte currentFirst;
                if(code<nextCode)
                {
                    if(code==ClearCode||code==EoiCode)throw new InvalidDataException("TIFF LZW control code reached the string table path.");
                    currentFirst=first[code];WriteLzwExpanded(code,nextCode,prefix,suffix,stack,output,ref outputCount);
                }
                else if(code==nextCode)
                {
                    // Standard LZW KwKwK case: the current string is previous + first(previous).
                    currentFirst=first[previous];WriteLzwExpanded(previous,nextCode,prefix,suffix,stack,output,ref outputCount);WriteLzwByte(output,ref outputCount,currentFirst);
                }
                else throw new InvalidDataException("TIFF LZW code references an entry that has not been defined.");

                if(nextCode<TableSize)
                {
                    prefix[nextCode]=previous;suffix[nextCode]=currentFirst;first[nextCode]=first[previous];nextCode++;
                    // TIFF 6.0/Aldus uses the historical early-change transition: after
                    // creating entry 510, the next code (511) is already read as 10 bits.
                    if(codeWidth<12&&nextCode==((1<<codeWidth)-1))codeWidth++;
                }
                previous=code;
            }
            if(!sawEoi)throw new InvalidDataException("TIFF LZW block ended without EndOfInformation code.");
            if(outputCount!=expected)throw new InvalidDataException("LZW TIFF block decoded to "+outputCount.ToString(CultureInfo.InvariantCulture)+" bytes; expected "+expected.ToString(CultureInfo.InvariantCulture)+".");
            return output;
        }

        private static bool TryReadTiffLzwCode(byte[] data,ref int index,ref uint bitBuffer,ref int bitCount,int width,out int code)
        {
            while(bitCount<width)
            {
                if(index>=data.Length){code=0;return false;}
                bitBuffer=(bitBuffer<<8)|data[index++];bitCount+=8;
            }
            int remaining=bitCount-width;code=(int)((bitBuffer>>remaining)&((1u<<width)-1u));bitCount=remaining;bitBuffer=remaining==0?0u:bitBuffer&((1u<<remaining)-1u);return true;
        }

        private static void WriteLzwExpanded(int code,int nextCode,int[] prefix,byte[] suffix,byte[] stack,byte[] output,ref int outputCount)
        {
            int depth=0,current=code;
            while(current>=256)
            {
                if(current<258||current>=nextCode||depth>=4096)throw new InvalidDataException("Corrupt TIFF LZW string table.");
                stack[depth++]=suffix[current];current=prefix[current];
            }
            if(current<0||current>255||depth>=stack.Length)throw new InvalidDataException("Corrupt TIFF LZW literal root.");stack[depth++]=(byte)current;
            for(int i=depth-1;i>=0;i--)WriteLzwByte(output,ref outputCount,stack[i]);
        }

        private static void WriteLzwByte(byte[] output,ref int outputCount,byte value)
        {
            if(outputCount>=output.Length)throw new InvalidDataException("TIFF LZW block expands beyond declared sample size.");output[outputCount++]=value;
        }

        private static byte[] Inflate(byte[] stored,int expected)
        {
            Exception? first=null;try{return InflateCore(stored,0,stored.Length,expected);}catch(Exception ex)when(ex is InvalidDataException||ex is IOException){first=ex;}
            // Some net48/netstandard DeflateStream implementations expect raw DEFLATE while TIFF
            // compression tag 8 commonly carries a zlib wrapper. Retry without the RFC1950 header
            // and Adler-32 trailer when the header is structurally valid.
            if(stored.Length>6&&IsZlibHeader(stored[0],stored[1]))
            {
                try{return InflateCore(stored,2,stored.Length-6,expected);}catch(Exception ex)when(ex is InvalidDataException||ex is IOException){throw new InvalidDataException("Unable to decode TIFF DEFLATE block with either native or zlib-wrapper handling.",ex);}
            }
            throw new InvalidDataException("Unable to decode TIFF DEFLATE block.",first);
        }
        private static byte[] InflateCore(byte[] data,int offset,int count,int expected)
        {
            using(var input=new MemoryStream(data,offset,count,false))using(var ds=new DeflateStream(input,CompressionMode.Decompress,true))using(var output=new MemoryStream(expected))
            {byte[] buffer=new byte[8192];int total=0;while(true){int n=ds.Read(buffer,0,buffer.Length);if(n<=0)break;total=checked(total+n);if(total>expected)throw new InvalidDataException("TIFF DEFLATE block expands beyond declared sample size.");output.Write(buffer,0,n);}return output.ToArray();}
        }
        private static bool IsZlibHeader(byte cmf,byte flg)=>((cmf&0x0F)==8)&&(((cmf<<8)+flg)%31==0);

        private static void UndoHorizontalPredictor32(byte[] block,int samplesPerRow,int rows,bool little)
        {
            const int bytesPerSample=4;int rowBytes=checked(samplesPerRow*bytesPerSample);if(block.Length!=checked(rowBytes*rows))throw new InvalidDataException("Horizontal predictor block size mismatch.");
            for(int row=0;row<rows;row++)for(int sample=1;sample<samplesPerRow;sample++)
            {
                int current=row*rowBytes+sample*bytesPerSample,previous=current-bytesPerSample;uint c=ReadU32(block,current,little),p=ReadU32(block,previous,little);WriteU32(block,current,unchecked(c+p),little);
            }
        }
        private static uint ReadU32(byte[] data,int offset,bool little)=>little?(uint)(data[offset]|data[offset+1]<<8|data[offset+2]<<16|data[offset+3]<<24):(uint)(data[offset+3]|data[offset+2]<<8|data[offset+1]<<16|data[offset]<<24);
        private static void WriteU32(byte[] data,int offset,uint value,bool little)
        {
            if(little){data[offset]=(byte)value;data[offset+1]=(byte)(value>>8);data[offset+2]=(byte)(value>>16);data[offset+3]=(byte)(value>>24);}
            else{data[offset]=(byte)(value>>24);data[offset+1]=(byte)(value>>16);data[offset+2]=(byte)(value>>8);data[offset+3]=(byte)value;}
        }

        private static void UndoFloatingPredictor(byte[] block,int samplesPerRow,int rows)
        {
            const int bytesPerSample=4;int rowBytes=checked(samplesPerRow*bytesPerSample);if(block.Length!=checked(rowBytes*rows))throw new InvalidDataException("Floating predictor block size mismatch.");byte[] temp=new byte[rowBytes];
            for(int row=0;row<rows;row++)
            {
                int start=row*rowBytes;for(int i=1;i<rowBytes;i++)block[start+i]=unchecked((byte)(block[start+i]+block[start+i-1]));Buffer.BlockCopy(block,start,temp,0,rowBytes);
                for(int sample=0;sample<samplesPerRow;sample++)for(int b=0;b<bytesPerSample;b++){int plane=BitConverter.IsLittleEndian?bytesPerSample-b-1:b;block[start+sample*bytesPerSample+b]=temp[plane*samplesPerRow+sample];}
            }
        }

        private static float ReadSample(byte[] data, int offset, int bytesPerSample, bool little, float noData, Predicate<float>? isMissing)
        {
            float sample = bytesPerSample == 2
                ? unchecked((short)(little ? data[offset] | data[offset + 1] << 8 : data[offset] << 8 | data[offset + 1]))
                : ReadFloat(data, offset, little);
            return Normalize(sample, noData, isMissing);
        }
        private static float ReadFloat(byte[] data,int offset,bool little){byte[] b={data[offset],data[offset+1],data[offset+2],data[offset+3]};if(BitConverter.IsLittleEndian!=little)Array.Reverse(b);return BitConverter.ToSingle(b,0);}
        private static float Normalize(float value,float noData,Predicate<float>? isMissing){if(float.IsNaN(value)||value==noData||isMissing?.Invoke(value)==true)return float.NaN;if(float.IsInfinity(value))throw new InvalidDataException("Infinite elevation sample in TIFF.");return value;}
        private static int ReadEpsg(Dictionary<ushort,Entry> e,BinaryReader br,bool little,TerrainSourceCrs fallback)
        {
            if (!e.ContainsKey(34735)) return (int)fallback;
            uint[] keys = UInt(e, br, little, 34735);
            if (keys.Length < 4) return (int)fallback;
            int modelType = FindInlineGeoKey(keys, 1024);
            int projected = FindInlineGeoKey(keys, 3072);
            int geographic = FindInlineGeoKey(keys, 2048);
            if (modelType == 1 && projected == 32767 && e.ContainsKey(34737)
                && Ascii(e, br, 34737).TrimEnd('|', '\0') == "EPSG:3857")
                return 3857; // Géoplateforme writes its Web Mercator CRS as a citation.
            if (modelType == 1 && projected > 0) return projected;
            if (modelType == 2 && geographic > 0) return geographic;
            if (projected > 0) return projected;
            if (geographic > 0) return geographic;
            return (int)fallback;
        }
        private static int FindInlineGeoKey(uint[] keys,uint keyId){int n=(int)keys[3];for(int i=0;i<n;i++){int p=4+i*4;if(p+3>=keys.Length)break;if(keys[p]==keyId&&keys[p+1]==0)return checked((int)keys[p+3]);}return 0;}
        private static int ReadRasterType(Dictionary<ushort,Entry> e,BinaryReader br,bool little){if(!e.ContainsKey(34735))return 1;uint[] keys=UInt(e,br,little,34735);if(keys.Length<4)return 1;int n=(int)keys[3];for(int i=0;i<n;i++){int p=4+i*4;if(p+3>=keys.Length)break;if(keys[p]==1025&&keys[p+1]==0)return (int)keys[p+3];}return 1;}
        private static uint[] UInt(Dictionary<ushort,Entry> entries,BinaryReader br,bool little,ushort tag){if(!entries.TryGetValue(tag,out Entry? e)||e==null)throw new InvalidDataException("Required TIFF tag missing: "+tag);int size=TypeSize(e.Type);if(size<=0)throw new NotSupportedException("Unsupported TIFF field type.");long bytes=checked((long)e.Count*size),save=br.BaseStream.Position;br.BaseStream.Position=bytes<=4?e.InlinePosition:e.ValueOffset;uint[] result=new uint[checked((int)e.Count)];for(int i=0;i<result.Length;i++)result[i]=e.Type==3?ReadU16(br,little):e.Type==4?ReadU32(br,little):throw new NotSupportedException("Expected SHORT/LONG TIFF field.");br.BaseStream.Position=save;return result;}
        private static double[] Double(Dictionary<ushort,Entry> entries,BinaryReader br,bool little,ushort tag){Entry e=entries[tag];if(e.Type!=12)throw new NotSupportedException("Expected DOUBLE TIFF field.");long save=br.BaseStream.Position;br.BaseStream.Position=e.ValueOffset;double[] r=new double[checked((int)e.Count)];for(int i=0;i<r.Length;i++)r[i]=ReadF64(br,little);br.BaseStream.Position=save;return r;}
        private static string Ascii(Dictionary<ushort,Entry> entries,BinaryReader br,ushort tag){Entry e=entries[tag];if(e.Type!=2)throw new InvalidDataException("Expected ASCII TIFF field.");long save=br.BaseStream.Position;br.BaseStream.Position=e.Count<=4?e.InlinePosition:e.ValueOffset;byte[] b=br.ReadBytes((int)e.Count);br.BaseStream.Position=save;return Encoding.ASCII.GetString(b);}
        private static int TypeSize(ushort type)=>type==1||type==2?1:type==3?2:type==4?4:type==12?8:0;
        private static ushort ReadU16(BinaryReader br,bool little){byte[] b=br.ReadBytes(2);if(b.Length!=2)throw new EndOfStreamException();return little?(ushort)(b[0]|b[1]<<8):(ushort)(b[1]|b[0]<<8);}
        private static uint ReadU32(BinaryReader br,bool little){byte[] b=br.ReadBytes(4);if(b.Length!=4)throw new EndOfStreamException();return little?(uint)(b[0]|b[1]<<8|b[2]<<16|b[3]<<24):(uint)(b[3]|b[2]<<8|b[1]<<16|b[0]<<24);}
        private static double ReadF64(BinaryReader br,bool little){byte[] b=br.ReadBytes(8);if(b.Length!=8)throw new EndOfStreamException();if(BitConverter.IsLittleEndian!=little)Array.Reverse(b);return BitConverter.ToDouble(b,0);}
    }
}
