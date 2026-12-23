using DrishtiRemote.Core.Protocol;
using DrishtiRemote.Tests.Services;

namespace DrishtiRemote.Tests.Protocol;

public class ClipboardRulesTests
{
    private static byte[] PngBytes(params byte[] tail) =>
        [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, .. tail];

    [Fact]
    public void IsValidImage_RequiresPngSignatureAndSizeLimit()
    {
        Assert.True(ClipboardRules.IsValidImage(PngBytes(1, 2, 3)));
        Assert.False(ClipboardRules.IsValidImage(null));
        Assert.False(ClipboardRules.IsValidImage([]));
        Assert.False(ClipboardRules.IsValidImage([1, 2, 3, 4, 5, 6, 7, 8, 9]));
        Assert.False(ClipboardRules.IsValidImage([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0B]));

        var oversized = new byte[ClipboardRules.MaxImageBytes + 1];
        PngBytes().CopyTo(oversized, 0);
        Assert.False(ClipboardRules.IsValidImage(oversized));
    }

    [Fact]
    public void TryValidateFiles_FiltersMissingAndEnforcesCountAndSize()
    {
        var root = Path.Combine(Path.GetTempPath(), "drishti-clipboard-rules-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var files = new List<string>();
            for (var i = 0; i < ClipboardRules.MaxFiles; i++)
            {
                var path = Path.Combine(root, $"f{i}.txt");
                File.WriteAllText(path, $"file {i}");
                files.Add(path);
            }

            var candidates = new List<string>(files) { Path.Combine(root, "missing.txt"), files[0] };
            Assert.True(ClipboardRules.TryValidateFiles(candidates, out var valid, out var error));
            Assert.Null(error);
            Assert.Equal(files, valid);

            var tooMany = new List<string>(files);
            var extra = Path.Combine(root, "extra.txt");
            File.WriteAllText(extra, "extra");
            tooMany.Add(extra);
            Assert.False(ClipboardRules.TryValidateFiles(tooMany, out var tooManyValid, out var tooManyError));
            Assert.Empty(tooManyValid);
            Assert.Contains("at most", tooManyError);

            var big = Path.Combine(root, "big.bin");
            using (var stream = new FileStream(big, FileMode.CreateNew, FileAccess.Write))
            {
                stream.SetLength(ClipboardRules.MaxFileBytes + 1);
            }

            Assert.False(ClipboardRules.TryValidateFiles([big], out _, out var bigError));
            Assert.Contains("larger than", bigError);

            var partFiles = new List<string>();
            for (var i = 0; i < 3; i++)
            {
                var part = Path.Combine(root, $"part{i}.bin");
                using (var stream = new FileStream(part, FileMode.CreateNew, FileAccess.Write))
                {
                    stream.SetLength(11L * 1024 * 1024);
                }

                partFiles.Add(part);
            }

            Assert.False(ClipboardRules.TryValidateFiles(partFiles, out _, out var totalError));
            Assert.Contains("more than", totalError);

            Assert.False(ClipboardRules.TryValidateFiles([], out _, out _));
            Assert.False(ClipboardRules.TryValidateFiles(null, out _, out _));
            Assert.False(ClipboardRules.TryValidateFiles([Path.Combine(root, "missing.txt")], out _, out var missingError));
            Assert.Null(missingError);
        }
        finally
        {
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch
            {
                // Best effort test cleanup.
            }
        }
    }

    [Fact]
    public void Read_PrefersFilesThenImageThenText()
    {
        var root = Path.Combine(Path.GetTempPath(), "drishti-clipboard-read-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var file = Path.Combine(root, "copied.txt");
            File.WriteAllText(file, "copied");

            var clipboard = new FakeClipboard { Text = "plain text" };
            var text = ClipboardRules.Read(clipboard);
            Assert.NotNull(text);
            Assert.Equal("plain text", text!.Text);
            Assert.Equal(ClipboardRules.TextSignature("plain text"), text.Signature);

            var png = PngBytes(4, 5);
            clipboard.ImagePng = png;
            var image = ClipboardRules.Read(clipboard);
            Assert.NotNull(image);
            Assert.Equal(png, image!.ImagePng);
            Assert.Equal(ClipboardRules.ImageSignature(png), image.Signature);

            clipboard.Files = [file];
            var files = ClipboardRules.Read(clipboard);
            Assert.NotNull(files);
            Assert.Equal([file], files!.Files);
            Assert.Equal(ClipboardRules.FilesSignature([file]), files.Signature);
            Assert.Null(files.Text);
            Assert.Null(files.ImagePng);

            clipboard.Text = null;
            clipboard.ImagePng = null;
            clipboard.Files = [];
            Assert.Null(ClipboardRules.Read(clipboard));
        }
        finally
        {
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch
            {
                // Best effort test cleanup.
            }
        }
    }

    [Fact]
    public void ControlMessage_ClipboardFileGroupFieldsRoundTrip()
    {
        var group = Guid.NewGuid().ToString("D");
        var message = new ControlMessage
        {
            Type = ControlTypes.FileStart,
            TransferId = Guid.NewGuid().ToString("D"),
            FileName = "a.txt",
            FileSize = 12,
            ClipboardGroup = group,
            ClipboardLast = true,
        };

        var decoded = ControlMessageSerializer.Deserialize(ControlMessageSerializer.SerializeToUtf8(message));
        Assert.NotNull(decoded);
        Assert.Equal(group, decoded!.ClipboardGroup);
        Assert.True(decoded.ClipboardLast);
    }
}
