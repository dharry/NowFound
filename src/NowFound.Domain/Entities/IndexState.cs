namespace NowFound.Domain.Entities;

/// <summary>
/// 検索対象フォルダの Indexer 実行状態。フォルダごとの DB（folder-{Id}.db）に 1 行だけ持つ。
/// </summary>
public class IndexState
{
    /// <summary>この DB が対応する検索対象フォルダ（main.db の SearchFolders.Id）。ファイルの取り違えを検出するために持つ。</summary>
    public int SearchFolderId { get; set; }

    /// <summary>前回走査時の収集設定（パス・隠し除外・除外パターン）のハッシュ。変わったらフル走査にする。</summary>
    public string SettingsHash { get; set; } = string.Empty;

    public DateTime LastScanUtc { get; set; }

    public DateTime LastFullScanUtc { get; set; }
}
