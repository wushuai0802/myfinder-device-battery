using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using AtkBattery;
using AtkBatteryTray;

static class FeedbackImagesTests {
    const string Relay="https://feedback.invalid/service";
    const string Issue="https://github.com/wushuai0802/myfinder-device-battery/issues/42";
    static int checks,failures;

    static void Check(bool value,string message){if(!value)throw new Exception(message);checks++;}
    static void Run(string name,Action action){try{action();Console.WriteLine("PASS "+name);}catch(Exception e){failures++;Console.Error.WriteLine("FAIL "+name+": "+e);}}
    static UpdateResponse Response(int status,string body){var bytes=Encoding.UTF8.GetBytes(body);return new UpdateResponse(status,new MemoryStream(bytes),bytes.Length,null,null);}
    static FeedbackReport Report(){return new FeedbackReport("fixture-version","fixture-windows",new WirelessDevice[0],new SuppressedDevice[0],new UnadaptedDevice[0],new ReaderHealth[0],new string[0]);}

    sealed class FakeHttp:IFeedbackTransport {
        internal Uri Uri;internal byte[] Body;internal int Calls;
        internal Func<Uri,byte[],UpdateResponse> Handler=delegate{return Response(201,"{\"number\":42,\"url\":\""+Issue+"\",\"replyAccess\":true}");};
        public UpdateResponse Post(Uri uri,byte[] body,CancellationToken token){Calls++;Uri=uri;Body=body;return Handler(uri,body);}
    }

    static Bitmap MakeNoisyBitmap(int width,int height){
        var bmp=new Bitmap(width,height,PixelFormat.Format24bppRgb);
        var rng=new Random(12345);
        for(int y=0;y<height;y+=2){
            for(int x=0;x<width;x+=2){
                var color=Color.FromArgb(rng.Next(256),rng.Next(256),rng.Next(256));
                bmp.SetPixel(x,y,color);
                if(x+1<width)bmp.SetPixel(x+1,y,color);
                if(y+1<height)bmp.SetPixel(x,y+1,color);
                if(x+1<width&&y+1<height)bmp.SetPixel(x+1,y+1,color);
            }
        }
        return bmp;
    }

    static void EncoderBoundsAndMetadataStrip(string output){
        // Small clean UI screenshot with injected EXIF tag encodes as lossless PNG with EXIF stripped.
        using(var bmp=new Bitmap(320,200,PixelFormat.Format32bppArgb)){
            using(var g=Graphics.FromImage(bmp)){g.Clear(Color.FromArgb(24,110,200));g.FillRectangle(Brushes.White,20,20,100,40);}
            var exif=(PropertyItem)System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(PropertyItem));
            exif.Id=0x010F;exif.Type=2;exif.Value=Encoding.ASCII.GetBytes("SecretCameraModel\0");exif.Len=exif.Value.Length;
            bmp.SetPropertyItem(exif);
            var res=FeedbackImageEncoder.EncodeImage(bmp,"ui.png");
            Check(res.Attachment!=null&&res.Error==null,"small bitmap encodes cleanly");
            using(var att=res.Attachment){
                Check(att.Mime=="image/png","small crisp image stays PNG");
                Check(att.Width==320&&att.Height==200,"dimensions preserved under 1600px");
                Check(att.ByteLength<=FeedbackImageEncoder.MaxEncodedBytes,"within 512 KiB");
                byte[] decoded=Convert.FromBase64String(att.Base64Data);
                Check(decoded[0]==0x89&&decoded[1]==0x50&&decoded[2]==0x4E&&decoded[3]==0x47,"valid PNG magic bytes");
                Check(!Encoding.ASCII.GetString(decoded).Contains("SecretCameraModel"),"EXIF tag bytes stripped from output");
                using(var ms=new MemoryStream(decoded,false))
                using(var reloaded=Image.FromStream(ms,false,true)){
                    Check(Array.IndexOf(reloaded.PropertyIdList,0x010F)<0,"EXIF property ID stripped");
                }
                Check(att.Thumbnail!=null&&att.Thumbnail.Width<=96&&att.Thumbnail.Height<=72,"thumbnail bounded");
            }
        }

        // Large noisy photo downscales to <= 1600px and falls back to JPEG <= 512 KiB.
        using(var huge=MakeNoisyBitmap(2400,1600)){
            var res=FeedbackImageEncoder.EncodeImage(huge,"photo.jpg");
            Check(res.Attachment!=null&&res.Error==null,"oversized noisy photo compresses cleanly");
            using(var att=res.Attachment){
                Check(att.Mime=="image/jpeg","large noisy photo converts to JPEG");
                Check(Math.Max(att.Width,att.Height)<=1600,"long edge clamped to <= 1600px");
                Check(att.ByteLength<=FeedbackImageEncoder.MaxEncodedBytes,"JPEG compressed under 512 KiB: "+att.ByteLength);
                byte[] decoded=Convert.FromBase64String(att.Base64Data);
                Check(decoded[0]==0xFF&&decoded[1]==0xD8&&decoded[2]==0xFF,"valid JPEG magic bytes");
            }
        }

        // Corrupt file fails cleanly without throwing.
        string badPath=Path.Combine(output,"corrupt.png");
        File.WriteAllText(badPath,"not a real png image");
        var badRes=FeedbackImageEncoder.EncodeFile(badPath);
        Check(badRes.Attachment==null&&!String.IsNullOrEmpty(badRes.Error),"corrupt file rejected with Chinese message");
    }

    static void PayloadCompatibilityAndEndpoints(){
        // 0 images -> original /feedback endpoint and exact 6 keys (no "images" key).
        var http0=new FakeHttp();
        var client0=new FeedbackClient(Relay,http0,new FeedbackSession());
        var res0=client0.Submit("ui","纯文字反馈不带图片",null,CancellationToken.None,new List<FeedbackImageAttachment>());
        Check(res0.Kind==FeedbackResultKind.Success,"0-image submit succeeds");
        Check(http0.Uri.AbsoluteUri==Relay+"/feedback","0-image uses legacy /feedback endpoint");
        var fields0=UpdateJson.Read<Dictionary<string,object>>(http0.Body,true);
        Check(!fields0.ContainsKey("images"),"0-image JSON omits images field completely");

        // With 1 image -> /feedback/with-images endpoint and images array present.
        using(var bmp=new Bitmap(120,80)){
            var enc=FeedbackImageEncoder.EncodeImage(bmp,"shot.png");
            using(var att=enc.Attachment){
                var list=new List<FeedbackImageAttachment> {att};
                var http1=new FakeHttp();
                var client1=new FeedbackClient(Relay,http1,new FeedbackSession());
                var res1=client1.Submit("ui","带一张截图的界面反馈",null,CancellationToken.None,list);
                Check(res1.Kind==FeedbackResultKind.Success,"with-images submit succeeds");
                Check(http1.Uri.AbsoluteUri==Relay+"/feedback/with-images","with-images routes to /feedback/with-images");
                var fields1=UpdateJson.Read<Dictionary<string,object>>(http1.Body,true);
                Check(fields1.ContainsKey("images"),"with-images JSON includes images field");

                // Relay returning 503 images_unavailable or 404 (legacy) maps cleanly to ImagesUnavailable.
                var http503=new FakeHttp {Handler=delegate{return Response(503,"{\"error\":\"images_unavailable\"}");}};
                var store503=new FeedbackStore(null);
                var res503=new FeedbackClient(Relay,http503,new FeedbackSession(),20000,store503).Submit("ui","带图但服务端未开 R2",null,CancellationToken.None,list);
                Check(res503.Kind==FeedbackResultKind.Unavailable&&res503.Failure==FeedbackFailure.ImagesUnavailable,"503 images_unavailable mapped");
                Check(store503.Snapshot().Records.Count==0,"503 images_unavailable cancels pending creation placeholder");

                var http404=new FakeHttp {Handler=delegate{return Response(404,"{\"error\":\"invalid\"}");}};
                var store404=new FeedbackStore(null);
                var res404=new FeedbackClient(Relay,http404,new FeedbackSession(),20000,store404).Submit("ui","旧版中继返回 404",null,CancellationToken.None,list);
                Check(res404.Kind==FeedbackResultKind.Unavailable&&res404.Failure==FeedbackFailure.ImagesUnavailable&&http404.Calls==1,"404 on with-images mapped to ImagesUnavailable without unsafe retry");
                Check(store404.Snapshot().Records.Count==0,"404 cancels placeholder");
            }
        }
    }

    static void SupplementWithImages(){
        var store=new FeedbackStore(null);
        store.Change(delegate(FeedbackData d){
            d.Records.Add(new FeedbackRecord {
                Number=42,Url=Issue,Category="ui",Summary="界面问题",
                ReplyKey=FeedbackProtocol.NewKey(),CanSupplement=true,
                CreatedAt=DateTime.UtcNow,LastActivityAt=DateTime.UtcNow,NextCheckAt=DateTime.UtcNow,
            });
        });
        var http=new FakeHttp {Handler=delegate{return Response(201,"{\"number\":42,\"commentId\":\"901\",\"duplicate\":false}");}};
        var replies=new FeedbackReplies(store,http,Relay);
        using(var bmp=new Bitmap(100,60))
        using(var att=FeedbackImageEncoder.EncodeImage(bmp,"supp.png").Attachment){
            var result=replies.Supplement(42,"补充一张截图用于排查",null,CancellationToken.None,new List<FeedbackImageAttachment> {att});
            Check(result.Kind==SupplementKind.Success,"supplement with image succeeds");
            Check(http.Uri.AbsoluteUri==Relay+"/feedback/supplement/with-images","supplement with image routes to /supplement/with-images");
            var fields=UpdateJson.Read<Dictionary<string,object>>(http.Body,true);
            Check(fields.ContainsKey("images"),"supplement JSON includes images");
        }

        // 503 images_unavailable clears Pending so user is not stuck in retry-only mode.
        var httpUnavail=new FakeHttp {Handler=delegate{return Response(503,"{\"error\":\"images_unavailable\"}");}};
        var repliesUnavail=new FeedbackReplies(store,httpUnavail,Relay);
        using(var bmp=new Bitmap(100,60))
        using(var att=FeedbackImageEncoder.EncodeImage(bmp,"supp2.png").Attachment){
            var result=repliesUnavail.Supplement(42,"补充截图未开启",null,CancellationToken.None,new List<FeedbackImageAttachment> {att});
            Check(result.Kind==SupplementKind.ImagesUnavailable,"supplement 503 images_unavailable mapped");
            Check(store.Find(42).Pending==null,"Pending cleared on ImagesUnavailable");
        }
    }

    static void StripControlCapAndFormRender(string output){
        FeedbackDraft.Clear();
        using(var bmp=new Bitmap(160,100)){
            using(var g=Graphics.FromImage(bmp)){g.Clear(Color.SteelBlue);g.FillEllipse(Brushes.Gold,20,20,60,60);}
            using(var form=new FeedbackForm(Report(),false,false,delegate{},delegate{},Relay,new FakeHttp())){
                form.Opacity=0;form.Show();Application.DoEvents();
                var found=form.Controls.Find("FeedbackImages",true);
                Check(found.Length==1,"FeedbackImages strip exists in FeedbackForm");
                var strip=(FeedbackImageStrip)found[0];
                string err;
                Check(strip.TryAddImage(bmp,"img1.png",out err)&&strip.ImageCount==1,"add 1st image");
                Check(strip.TryAddImage(bmp,"img2.png",out err)&&strip.ImageCount==2,"add 2nd image");
                Check(strip.TryAddImage(bmp,"img3.png",out err)&&strip.ImageCount==3,"add 3rd image");
                Check(!strip.TryAddImage(bmp,"img4.png",out err)&&strip.ImageCount==3&&err!=null&&err.Contains("3"),"4th image rejected at cap");
                Application.DoEvents();
                if(output!=null){
                    using(var shot=new Bitmap(form.Width,form.Height)){
                        form.DrawToBitmap(shot,new Rectangle(Point.Empty,shot.Size));
                        shot.Save(Path.Combine(output,"feedback-with-images-light.png"));
                    }
                }
                strip.RemoveAt(1);
                Check(strip.ImageCount==2,"remove middle thumbnail");
                form.Close();
            }
            // Draft preserves attached images when reopened with same entry category.
            Check(FeedbackDraft.HasImages,"closing without submit preserves images in draft");
            using(var reopened=new FeedbackForm(Report(),false,true,delegate{},delegate{},Relay,new FakeHttp())){
                reopened.Opacity=0;reopened.Show();Application.DoEvents();
                var strip=(FeedbackImageStrip)reopened.Controls.Find("FeedbackImages",true)[0];
                Check(strip.ImageCount==2,"reopened FeedbackForm restores 2 draft images");
                if(output!=null){
                    using(var shot=new Bitmap(reopened.Width,reopened.Height)){
                        reopened.DrawToBitmap(shot,new Rectangle(Point.Empty,shot.Size));
                        shot.Save(Path.Combine(output,"feedback-with-images-dark.png"));
                    }
                }
                reopened.Close();
            }
            FeedbackDraft.Clear();
        }
    }

    static void HardeningFileGuardsAndPreviewSafety(string output){
        // 1. UNC, control chars, invalid Windows chars, and directories are rejected safely without throwing
        var unc=FeedbackImageEncoder.EncodeFile(@"\\192.0.2.1\share\shot.png");
        Check(unc.Attachment==null&&unc.Error!=null&&unc.Error.Contains("本地"),"EncodeFile rejects UNC path without SMB probe");
        var badChar=FeedbackImageEncoder.EncodeFile(@"C:\bad|dir\shot.png");
        Check(badChar.Attachment==null&&badChar.Error!=null,"EncodeFile rejects invalid Windows path chars cleanly");
        var badColon=FeedbackImageEncoder.EncodeFile(@"C:\bad:stream\shot.png");
        Check(badColon.Attachment==null&&badColon.Error!=null,"EncodeFile rejects colon-malformed path cleanly");
        var dirRes=FeedbackImageEncoder.EncodeFile(output);
        Check(dirRes.Attachment==null&&dirRes.Error!=null,"EncodeFile rejects directory path cleanly");

        // 2. Corrupt base64 or non-image payload degrades to null instead of throwing in preview
        using(var corruptB64=new FeedbackImageAttachment("image/png","!!!not-valid-base64!!!",10,16,16,"bad.png",null)){
            Check(FeedbackImageEncoder.CreatePreviewBitmap(corruptB64)==null,"CreatePreviewBitmap returns null on invalid base64");
        }
        using(var corruptImg=new FeedbackImageAttachment("image/png",Convert.ToBase64String(new byte[]{1,2,3,4,5,6,7,8}),8,16,16,"bad2.png",null)){
            Check(FeedbackImageEncoder.CreatePreviewBitmap(corruptImg)==null,"CreatePreviewBitmap returns null on non-image bytes");
        }

        // 3. Repeated thumbnail strip repaints keep clip state balanced without GDI Region leaks
        using(var src=new Bitmap(64,48))
        using(var strip=new FeedbackImageStrip(new DialogTheme(true))){
            strip.Size=new Size(420,56);
            string err;
            Check(strip.TryAddImage(src,"a.png",out err)&&strip.TryAddImage(src,"b.png",out err)&&strip.TryAddImage(src,"c.png",out err),"add 3 thumbnails for repaint loop");
            using(var target=new Bitmap(420,56)){
                for(int i=0;i<60;i++)strip.DrawToBitmap(target,new Rectangle(0,0,420,56));
            }
            Check(strip.ImageCount==3,"60 consecutive strip repaints with clipped thumbnails succeed cleanly");
            // Zero-size paint does not throw
            strip.Size=new Size(0,0);
            using(var tiny=new Bitmap(2,2))
            using(var g=Graphics.FromImage(tiny)){
                typeof(FeedbackImageStrip).GetMethod("OnPaint",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic).Invoke(strip,new object[]{new PaintEventArgs(g,Rectangle.Empty)});
            }
            Check(true,"FeedbackImageStrip.OnPaint guards zero ClientSize cleanly");
        }

        // 4. EncodeImage catches disposed source Image safely instead of throwing ArgumentException
        var disposedImg=new Bitmap(16,16);
        disposedImg.Dispose();
        var disposedRes=FeedbackImageEncoder.EncodeImage(disposedImg,"disposed.png");
        Check(disposedRes.Attachment==null&&disposedRes.Error!=null,"EncodeImage handles disposed Image gracefully");

        // 5. EncodeFile allows regular image behind an NTFS junction ancestor and tolerates concurrent FileShare.ReadWrite|Delete holders
        string jRoot=Path.Combine(output,"img-junction-"+Guid.NewGuid().ToString("N"));
        string jReal=Path.Combine(jRoot,"real");
        string jLink=Path.Combine(jRoot,"link");
        try{
            Directory.CreateDirectory(jReal);
            string realImg=Path.Combine(jReal,"pic.png");
            using(var b=new Bitmap(16,16))b.Save(realImg,ImageFormat.Png);
            using(var holder=new FileStream(realImg,FileMode.Open,FileAccess.ReadWrite,FileShare.ReadWrite|FileShare.Delete)){
                var sharedRes=FeedbackImageEncoder.EncodeFile(realImg);
                Check(sharedRes.Attachment!=null&&sharedRes.Error==null,"EncodeFile reads cleanly while another process holds the image with ReadWrite|Delete sharing");
                if(sharedRes.Attachment!=null)sharedRes.Attachment.Dispose();
            }
            var mk=new System.Diagnostics.ProcessStartInfo {FileName="cmd.exe",Arguments="/c mklink /J \""+jLink+"\" \""+jReal+"\"",UseShellExecute=false,CreateNoWindow=true};
            using(var p=System.Diagnostics.Process.Start(mk))p.WaitForExit(5000);
            if(Directory.Exists(jLink)){
                var jRes=FeedbackImageEncoder.EncodeFile(Path.Combine(jLink,"pic.png"));
                Check(jRes.Attachment!=null&&jRes.Error==null,"EncodeFile allows regular image located behind NTFS junction ancestor");
                if(jRes.Attachment!=null)jRes.Attachment.Dispose();
            }
        }finally{
            try{if(Directory.Exists(jLink))Directory.Delete(jLink,false);}catch(IOException ex){SafeDiagnostic.Transition("feedback_images_test","cleanup_link:"+ex.GetType().Name);}
            try{if(Directory.Exists(jRoot))Directory.Delete(jRoot,true);}catch(IOException ex){SafeDiagnostic.Transition("feedback_images_test","cleanup_root:"+ex.GetType().Name);}
        }
    }

    static void CustomIconStoreHardeningChecks(string output){
        string dir=Path.Combine(output,"custom-icon-hardening-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        string iconPath=Path.Combine(dir,"sample.png");
        var prevBindings=DeviceSettings.Current;
        try{
            using(var bmp=new Bitmap(32,32,PixelFormat.Format32bppArgb)){
                using(var g=Graphics.FromImage(bmp)){g.Clear(Color.DeepSkyBlue);}
                bmp.Save(iconPath,ImageFormat.Png);
            }
            var pref=new AudioBindings();
            pref.SetDeviceCustomIcon("dev-rollback-test",iconPath);
            DeviceSettings.UseTransientConfiguration(pref);
            CustomDeviceIconStore.ClearCache();

            // 1. Valid local icon loads and draws through unconditional post-open handle validation.
            using(var canvas=new Bitmap(32,32))
            using(var g=Graphics.FromImage(canvas)){
                Check(CustomDeviceIconStore.TryDrawCustomIcon(g,"dev-rollback-test",new RectangleF(0,0,24,24),false),
                    "TryDrawCustomIcon succeeds with unconditional post-open handle validation");
            }

            // 2. Negative-cache entry stamped in the future recovers immediately after backward clock rollback.
            string missingPath=Path.Combine(dir,"delayed.png");
            pref.SetDeviceCustomIcon("dev-missing-test",missingPath);
            DeviceSettings.UseTransientConfiguration(pref);
            using(var canvas=new Bitmap(32,32))
            using(var g=Graphics.FromImage(canvas)){
                Check(!CustomDeviceIconStore.TryDrawCustomIcon(g,"dev-missing-test",new RectangleF(0,0,24,24),false),
                    "missing icon populates negative cache cleanly");
                // Stamp existing negative cache entry 2 hours into the future (simulating system clock rollback).
                var cacheField=typeof(CustomDeviceIconStore).GetField("Cache",System.Reflection.BindingFlags.Static|System.Reflection.BindingFlags.NonPublic);
                var dict=cacheField.GetValue(null) as System.Collections.IDictionary;
                string normMissing=CustomDeviceIconStore.NormalizeIconPath(missingPath);
                object entry=dict[normMissing];
                Check(entry!=null,"negative cache entry recorded");
                entry.GetType().GetField("CheckedUtc",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic).SetValue(entry,DateTime.UtcNow.AddHours(2));
                // Now materialize the icon file: rollback guard must re-stat immediately instead of staying stuck negative for 2 hours.
                File.Copy(iconPath,missingPath,true);
                Check(CustomDeviceIconStore.TryDrawCustomIcon(g,"dev-missing-test",new RectangleF(0,0,24,24),false),
                    "negative cache recovers immediately after backward clock rollback instead of pinning null");
            }

            // 3. Leaf reparse points are only permitted when allowCloudFileReparse is true AND the reparse tag is a verified cloud placeholder.
            Check(CustomDeviceIconStore.IsAllowedLeafReparsePoint(iconPath,FileAttributes.Normal,false),
                "regular non-reparse file is allowed");
            Check(!CustomDeviceIconStore.IsAllowedLeafReparsePoint(iconPath,FileAttributes.ReparsePoint,false),
                "leaf reparse point is rejected when allowCloudFileReparse is false");
            Check(!CustomDeviceIconStore.IsAllowedLeafReparsePoint(iconPath,FileAttributes.ReparsePoint,true),
                "non-cloud leaf reparse point is rejected even when allowCloudFileReparse is true");
            CustomDeviceIconStore.CloudPlaceholderOverride=delegate{return true;};
            try{
                Check(CustomDeviceIconStore.IsAllowedLeafReparsePoint(iconPath,FileAttributes.ReparsePoint,true),
                    "verified cloud placeholder leaf reparse point is permitted during ImportIconForDevice");
                Check(!CustomDeviceIconStore.IsAllowedLeafReparsePoint(iconPath,FileAttributes.ReparsePoint,false),
                    "cloud placeholder leaf reparse point stays rejected when allowCloudFileReparse is false");
            }finally{
                CustomDeviceIconStore.CloudPlaceholderOverride=null;
            }
        }finally{
            CustomDeviceIconStore.ClearCache();
            DeviceSettings.UseTransientConfiguration(prevBindings);
            try{if(Directory.Exists(dir))Directory.Delete(dir,true);}catch(IOException){ /* temp cleanup */ }
        }
    }

    static void WriteCraftedPngHeader(string path,int w,int h){
        byte[] buf=new byte[]{
            0x89,0x50,0x4E,0x47,0x0D,0x0A,0x1A,0x0A,
            0x00,0x00,0x00,0x0D,(byte)'I',(byte)'H',(byte)'D',(byte)'R',
            (byte)((w>>24)&0xFF),(byte)((w>>16)&0xFF),(byte)((w>>8)&0xFF),(byte)(w&0xFF),
            (byte)((h>>24)&0xFF),(byte)((h>>16)&0xFF),(byte)((h>>8)&0xFF),(byte)(h&0xFF),
            0x08,0x06,0x00,0x00,0x00
        };
        File.WriteAllBytes(path,buf);
    }

    static void WriteCraftedJpegSofHeader(string path,int w,int h){
        byte[] buf=new byte[]{
            0xFF,0xD8,
            0xFF,0xE0,0x00,0x10,0x4A,0x46,0x49,0x46,0x00,0x01,0x01,0x00,0x00,0x01,0x00,0x01,0x00,0x00,
            0xFF,0xC0,0x00,0x11,0x08,
            (byte)((h>>8)&0xFF),(byte)(h&0xFF),
            (byte)((w>>8)&0xFF),(byte)(w&0xFF),
            0x03,0x01,0x22,0x00,0x02,0x11,0x01,0x03,0x11,0x01,
            0xFF,0xD9
        };
        File.WriteAllBytes(path,buf);
    }

    static void WriteCraftedBmpHeader(string path,int w,int h){
        byte[] buf=new byte[54];
        buf[0]=(byte)'B';buf[1]=(byte)'M';
        buf[14]=40;
        buf[18]=(byte)(w&0xFF);buf[19]=(byte)((w>>8)&0xFF);buf[20]=(byte)((w>>16)&0xFF);buf[21]=(byte)((w>>24)&0xFF);
        buf[22]=(byte)(h&0xFF);buf[23]=(byte)((h>>8)&0xFF);buf[24]=(byte)((h>>16)&0xFF);buf[25]=(byte)((h>>24)&0xFF);
        File.WriteAllBytes(path,buf);
    }

    static void CustomCardImageStoreChecks(string output){
        string dir=Path.Combine(output,"custom-card-img-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var prevBindings=DeviceSettings.Current;
        string prevDataDir=DeviceSettings.DataDirectoryOverride;
        DeviceSettings.DataDirectoryOverride=Path.Combine(dir,"appdata");
        try{
            // 1. Transparent cutout auto-trim and opacity detection
            string paddedPng=Path.Combine(dir,"padded-cutout.png");
            using(var bmp=new Bitmap(200,200,PixelFormat.Format32bppArgb))
            using(var g=Graphics.FromImage(bmp)){
                g.Clear(Color.Transparent);
                using(var b=new SolidBrush(Color.Black))g.FillRectangle(b,80,85,40,30);
                bmp.Save(paddedPng,ImageFormat.Png);
            }
            Bitmap preparedTrim;bool hasTransTrim;string errTrim;
            Check(AtkBatteryTray.CustomDeviceCardImageStore.TryPreparePreview(paddedPng,out preparedTrim,out hasTransTrim,out errTrim)&&preparedTrim!=null,
                "TryPreparePreview accepts transparent padded PNG ("+(errTrim??"ok")+")");
            Check(hasTransTrim,"transparent cutout reports hasTransparency=true");
            Check(preparedTrim.Width<=44&&preparedTrim.Height<=34,"Auto-Trim crops excessive transparent margins ("+preparedTrim.Width+"x"+preparedTrim.Height+")");
            if(preparedTrim!=null)preparedTrim.Dispose();

            // 2. Completely transparent PNG is rejected cleanly
            string blankPng=Path.Combine(dir,"blank.png");
            using(var bmp=new Bitmap(64,64,PixelFormat.Format32bppArgb))
            using(var g=Graphics.FromImage(bmp)){g.Clear(Color.Transparent);bmp.Save(blankPng,ImageFormat.Png);}
            Bitmap blankOut;bool blankTrans;string blankErr;
            Check(!AtkBatteryTray.CustomDeviceCardImageStore.TryPreparePreview(blankPng,out blankOut,out blankTrans,out blankErr)&&blankOut==null,
                "completely transparent PNG is rejected");
            Check(!String.IsNullOrEmpty(blankErr),"completely transparent PNG explains reason");

            // 3. Opaque BMP/JPG + long-edge downscale to <=512 + EXIF orientation 6 rotation
            string largeBmp=Path.Combine(dir,"large-photo.bmp");
            using(var bmp=new Bitmap(900,600,PixelFormat.Format24bppRgb))
            using(var g=Graphics.FromImage(bmp)){g.Clear(Color.SteelBlue);bmp.Save(largeBmp,ImageFormat.Bmp);}
            Bitmap prepBmp;bool transBmp;string errBmp;
            Check(AtkBatteryTray.CustomDeviceCardImageStore.TryPreparePreview(largeBmp,out prepBmp,out transBmp,out errBmp)&&prepBmp!=null,
                "BMP card image prepares cleanly");
            Check(!transBmp,"opaque BMP reports hasTransparency=false");
            Check(prepBmp.Width==512&&prepBmp.Height<=512,"oversized card image downscales long edge to 512px ("+prepBmp.Width+"x"+prepBmp.Height+")");
            if(prepBmp!=null)prepBmp.Dispose();

            string rotJpg=Path.Combine(dir,"oriented.jpg");
            using(var seed=new Bitmap(120,60,PixelFormat.Format24bppRgb))
            using(var g=Graphics.FromImage(seed)){g.Clear(Color.DarkSlateGray);seed.Save(rotJpg,ImageFormat.Jpeg);}
            string rotJpg2=Path.Combine(dir,"oriented6.jpg");
            using(var img=Image.FromFile(rotJpg)){
                var prop=img.PropertyItems.Length>0?img.PropertyItems[0]:(System.Drawing.Imaging.PropertyItem)System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(System.Drawing.Imaging.PropertyItem));
                prop.Id=0x0112;prop.Type=3;prop.Len=2;prop.Value=new byte[]{6,0};
                img.SetPropertyItem(prop);
                img.Save(rotJpg2,ImageFormat.Jpeg);
            }
            Bitmap prepRot;bool transRot;string errRot;
            Check(AtkBatteryTray.CustomDeviceCardImageStore.TryPreparePreview(rotJpg2,out prepRot,out transRot,out errRot)&&prepRot!=null,
                "JPEG with EXIF Orientation 6 prepares cleanly");
            Check(prepRot.Height>prepRot.Width,"EXIF Orientation 6 rotates landscape 120x60 into portrait "+prepRot.Width+"x"+prepRot.Height);
            Check(Array.IndexOf(prepRot.PropertyIdList,0x0112)<0,"EXIF metadata is stripped from normalized bitmap");
            if(prepRot!=null)prepRot.Dispose();

            // 4. Header pixel-bomb, format, UNC, and missing-file rejection before full decode
            string bombPng=Path.Combine(dir,"bomb.png");
            string bombJpg=Path.Combine(dir,"bomb.jpg");
            string bombBmp=Path.Combine(dir,"bomb.bmp");
            string webpPath=Path.Combine(dir,"sample.webp");
            WriteCraftedPngHeader(bombPng,4097,64);
            WriteCraftedJpegSofHeader(bombJpg,64,5000);
            WriteCraftedBmpHeader(bombBmp,4500,4500);
            File.WriteAllBytes(webpPath,new byte[]{82,73,70,70,12,0,0,0,87,69,66,80});
            Bitmap bOut;bool bTrans;string bErr;
            Check(!AtkBatteryTray.CustomDeviceCardImageStore.TryPreparePreview(bombPng,out bOut,out bTrans,out bErr)&&bErr.Contains("4096"),"PNG header >4096px rejected pre-decode");
            Check(!AtkBatteryTray.CustomDeviceCardImageStore.TryPreparePreview(bombJpg,out bOut,out bTrans,out bErr)&&bErr.Contains("4096"),"JPEG SOF header >4096px rejected pre-decode");
            Check(!AtkBatteryTray.CustomDeviceCardImageStore.TryPreparePreview(bombBmp,out bOut,out bTrans,out bErr)&&bErr.Contains("4096"),"BMP header >4096px rejected pre-decode");
            Check(!AtkBatteryTray.CustomDeviceCardImageStore.TryPreparePreview(webpPath,out bOut,out bTrans,out bErr)&&bErr.Contains("WebP"),".webp returns explicit hint");
            Check(AtkBatteryTray.CustomDeviceCardImageStore.NormalizeCardImagePath(@"\\server\share\pic.png",true)==null,"UNC path rejected");
            Check(AtkBatteryTray.CustomDeviceCardImageStore.NormalizeCardImagePath("relative\\pic.png",true)==null,"relative path rejected");

            // 5. Ancestor NTFS junction & shared-open allowed; LRU cache & zero GDI handle leak
            string jRoot=Path.Combine(dir,"jroot");
            string jReal=Path.Combine(jRoot,"real");
            string jLink=Path.Combine(jRoot,"link");
            Directory.CreateDirectory(jReal);
            string jSrc=Path.Combine(jReal,"device.png");
            File.Copy(paddedPng,jSrc,true);
            var mk=new System.Diagnostics.ProcessStartInfo {FileName="cmd.exe",Arguments="/c mklink /J \""+jLink+"\" \""+jReal+"\"",UseShellExecute=false,CreateNoWindow=true};
            using(var p=System.Diagnostics.Process.Start(mk))p.WaitForExit(5000);
            if(Directory.Exists(jLink)){
                string viaJunc=Path.Combine(jLink,"device.png");
                using(var hold=new FileStream(viaJunc,FileMode.Open,FileAccess.ReadWrite,FileShare.ReadWrite|FileShare.Delete)){
                    string mPath;bool mTrans;string mErr;
                    Check(AtkBatteryTray.CustomDeviceCardImageStore.ImportCardImageForDevice("dev-junc",viaJunc,out mPath,out mTrans,out mErr)&&File.Exists(mPath),
                        "ImportCardImageForDevice accepts ancestor NTFS junction while shared-open");
                    AtkBatteryTray.CustomDeviceCardImageStore.DeleteManagedCardImageIfUnreferenced(mPath,new AudioBindings());
                    Check(!File.Exists(mPath),"DeleteManagedCardImageIfUnreferenced cleans unreferenced file");
                }
            }

            // Bounded LRU cache (24) & zero unbounded GDI handle leak across 60 renders
            var palDark=AtkBatteryTray.ThemePalette.For("ocean",true);
            var pref=new AudioBindings();
            for(int i=0;i<30;i++){
                string fImg=Path.Combine(dir,"cache-"+i+".png");
                using(var b=new Bitmap(40,40,PixelFormat.Format32bppArgb))
                using(var g=Graphics.FromImage(b)){g.Clear(Color.FromArgb(200,10+i*4,80,180));b.Save(fImg,ImageFormat.Png);}
                pref.SetDeviceCustomCardImage("dev-lru-"+i,fImg);
            }
            DeviceSettings.UseTransientConfiguration(pref);
            AtkBatteryTray.CustomDeviceCardImageStore.ClearCache();
            uint gdiBefore=AtkBatteryTray.CustomDeviceCardImageStore.GetProcessGdiHandleCount();
            using(var canvas=new Bitmap(220,120,PixelFormat.Format32bppArgb))
            using(var g=Graphics.FromImage(canvas)){
                for(int r=0;r<60;r++){
                    int idx=r%30;
                    Check(AtkBatteryTray.CustomDeviceCardImageStore.TryDrawCardImage(g,"dev-lru-"+idx,new RectangleF(10,10,196,94),8f,r%2==0?"contain":"cover",true,palDark,r%3==0,r%5==0),
                        "LRU draw succeeds for dev-lru-"+idx);
                }
            }
            Check(AtkBatteryTray.CustomDeviceCardImageStore.ActiveCacheCount<=AtkBatteryTray.CustomDeviceCardImageStore.MaxCacheEntries,
                "LRU cache bounded <= 24 (actual="+AtkBatteryTray.CustomDeviceCardImageStore.ActiveCacheCount+")");
            Check(AtkBatteryTray.CustomDeviceCardImageStore.ActiveRenderCacheCount>0&&AtkBatteryTray.CustomDeviceCardImageStore.ActiveRenderCacheCount<=AtkBatteryTray.CustomDeviceCardImageStore.MaxRenderCacheEntries,
                "Prescaled render cache active and bounded <= 24 (actual="+AtkBatteryTray.CustomDeviceCardImageStore.ActiveRenderCacheCount+")");
            AtkBatteryTray.CustomDeviceCardImageStore.ClearCache();
            Check(AtkBatteryTray.CustomDeviceCardImageStore.ActiveRenderCacheCount==0,"ClearCache releases all prescaled render cache entries");
            uint gdiAfter=AtkBatteryTray.CustomDeviceCardImageStore.GetProcessGdiHandleCount();
            Check(gdiBefore==0||gdiAfter<=gdiBefore+6,"GDI handles do not leak across repeated draws and cache eviction ("+gdiBefore+" -> "+gdiAfter+")");
        }finally{
            AtkBatteryTray.CustomDeviceCardImageStore.ClearCache();
            DeviceSettings.DataDirectoryOverride=prevDataDir;
            DeviceSettings.UseTransientConfiguration(prevBindings);
            try{string jLinkClean=Path.Combine(dir,"jroot","link");if(Directory.Exists(jLinkClean))Directory.Delete(jLinkClean,false);}catch(Exception ex){SafeDiagnostic.Transition("feedback_images_test","cleanup_link:"+ex.GetType().Name);}
            try{if(Directory.Exists(dir))Directory.Delete(dir,true);}catch(Exception ex){SafeDiagnostic.Transition("feedback_images_test","cleanup_dir:"+ex.GetType().Name);}
        }
    }

    static bool HasCjk(string text){
        if(String.IsNullOrEmpty(text))return false;
        foreach(char c in text)if((c>='\u3400'&&c<='\u4dbf')||(c>='\u4e00'&&c<='\u9fff'))return true;
        return false;
    }
    static void EnglishLocalizationNoCjkLeak(string output){
        try{
            Localization.SetLanguage("en-US");
            Check(!HasCjk(FeedbackImageEncoder.EncodeFile("").Error),"en-US empty path error has no CJK");
            Check(!HasCjk(FeedbackImageEncoder.EncodeFile(@"\\192.0.2.1\share\a.png").Error),"en-US UNC error has no CJK");
            Check(!HasCjk(FeedbackImageEncoder.EncodeFile(output).Error),"en-US directory error has no CJK");
            Check(!HasCjk(FeedbackImageEncoder.EncodeImage(null).Error),"en-US null image error has no CJK");
            using(var bmp=new Bitmap(16,16))
            using(var att=FeedbackImageEncoder.EncodeImage(bmp).Attachment){
                Check(att!=null&&!HasCjk(att.Name),"en-US default screenshot name has no CJK");
            }
            using(var strip=new FeedbackImageStrip(new DialogTheme(false)))
            using(var bmp=new Bitmap(16,16)){
                Check(!HasCjk(strip.AccessibleName),"en-US strip AccessibleName has no CJK");
                string err;
                Check(!strip.TryAddFiles(new[]{"not-an-image.txt"},out err)&&!HasCjk(err),"en-US unsupported extension error has no CJK");
                for(int i=0;i<3;i++)Check(strip.TryAddImage(bmp,"p"+i+".png",out err),"add image "+i);
                Check(!strip.TryAddImage(bmp,"p4.png",out err)&&!HasCjk(err),"en-US max image error has no CJK");
            }
        }finally{
            Localization.SetLanguage("zh-CN");
        }
    }
    [STAThread] static int Main(string[] args){
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        string output=args.Length>0?args[0]:Path.Combine(Path.GetTempPath(),"myfinder-feedback-images-tests");
        Directory.CreateDirectory(output);
        Run("encoder bounds and EXIF strip",delegate{EncoderBoundsAndMetadataStrip(output);});
        Run("payload compatibility and endpoints",PayloadCompatibilityAndEndpoints);
        Run("supplement with images",SupplementWithImages);
        Run("image strip cap, draft and form render",delegate{StripControlCapAndFormRender(output);});
        Run("file guards, corrupt preview safety, and clipped thumbnail repaints",delegate{HardeningFileGuardsAndPreviewSafety(output);});
        Run("CustomDeviceIconStore clock rollback and post-open handle guards",delegate{CustomIconStoreHardeningChecks(output);});
        Run("CustomDeviceCardImageStore trim, EXIF, header guards, and GDI safety",delegate{CustomCardImageStoreChecks(output);});
        Run("en-US feedback images localization has no CJK leaks",delegate{EnglishLocalizationNoCjkLeak(output);});
        Console.WriteLine(checks+" feedback-image checks, "+failures+" failed groups");
        return failures==0?0:1;
    }
}
