using System.Text;

namespace NowFound.Application.Indexing;

/// <summary>フォルダパスとファイル名からフルパスを組み立てる（フルパスは DB に保存しない）。</summary>
public static class FilePaths
{
    /// <summary>末尾が区切り文字のフォルダ（C:\ など）でも区切りが重複しない。スキャナーが得る FullName と一致する。</summary>
    public static string Combine(string folderPath, string name) => Path.Join(folderPath, name);

    /// <summary>
    /// DB（UTF-8）に保存したときと同じ文字列にする。Windows のファイル名には対になっていないサロゲートが入り得るが、
    /// UTF-8 では表せず U+FFFD に置き換わって保存されるため、そのままでは保存済みの行と一致しない。
    /// </summary>
    public static string ToStorable(string value) =>
        value.AsSpan().ContainsAnyInRange('\uD800', '\uDFFF') ? Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(value)) : value;
}
