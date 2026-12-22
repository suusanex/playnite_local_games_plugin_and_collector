# ローカルゲームカタログ（Playnite 統合管理・AI パーソナルデータ連携）

DLsite や DMM / FANZA など複数ストアで購入した同人作品（ゲーム・CG集・漫画・ボイス等）を、1 つの Playnite ライブラリで横断管理し、Playnite を正本として購入元ストア情報を含まない AI 向けパーソナルデータ CSV を書き出すためのツールとプラグインです。

移行後の評価・お気に入り・カテゴリ・タグ・インストール先などの正本は **Playnite** に置きます。通常のライブラリ更新や差分追加では、ユーザーが Playnite 上で更新した状態（評価の消去やタグ削除を含む）を上書きしません。

## 前提

- .NET SDK 10 以降（collector およびデプロイスクリプトは File-based apps。複数ファイル構成の `DlsiteCollector.cs` は .NET 11 SDK 以降を使用）。
- Playnite 10（この環境でのビルド確認はインストール済みの `Playnite.SDK.dll` 6.20）。
- 入力 CSV は UTF-8（BOM あり／なし両対応）。

## 対象範囲と非対象

### 対象

- DLsite・DMM / FANZA・その他ストア（`booth` 等）のゲームおよび電子データ（CG集・漫画・ボイス等）の単一リスト管理（`source` + `sourceId` の安定 ID で識別）
- 初回移行 CSV による購入日（`Added`）・5 段階評価（`UserScore`）・お気に入り（`Favorite`）・カテゴリ・タグ・インストール先の引き継ぎ（PR #2 で登録済みの既存作品への補完を含む）
- 差分 CSV + `--merge` による日常の新規購入作品追加
- カバー画像および 1 枚目のサンプル画像（無い場合や同一 URL の場合はカバー画像を共用）の背景表示
- 既存の `Product page` リンクによるストアページ起動と、インストール済み作品の `インストール先フォルダを開く` 操作
- 購入元ストア情報を含まない AI 向けパーソナルデータ CSV の書き出し（Playnite → CSV の一方向）

### 非対象

- ストアへのログイン、購入履歴の自動スクレイピング
- ゲーム・電子データ本体のダウンロード、インストール、起動
- ゲーム・CG集・漫画の内容閲覧機能
- AI パーソナルデータ CSV から Playnite への継続的な逆同期（評価の正本は Playnite）
- `Game.Icon` の個別生成（カバー画像の二重保存を避けるため非対応）

## 運用フロー全体

1. **初回移行 CSV の準備（利用者作業）**:
   - **DLsite**: 購入履歴・評価済み作品一覧・既存のローカル購入記録から、作品 ID（`RJ...` / `VJ...` / `BJ...`）・購入日・5 段階評価（未評価は空欄）・お気に入り・種別（`ゲーム` / `CG集` / `漫画` 等）を CSV にまとめます。
   - **DMM / FANZA**: 購入履歴画面（FANZA 同人 購入済み作品 / DMM GAMES ライブラリ / DMM ブックス購入履歴）または購入確認メールから、作品 ID（`d_...` 等）または商品 URL・購入日・種別・任意の初期評価／お気に入りを同じ CSV にまとめます。
   - **その他ストア（BOOTH 等）**: `source`・`key`・`title`・`product_url`・`purchase_date` などを同じ CSV にまとめます。ローカル画像があれば `cover_image` / `background_image` にパスを指定できます。
2. **カタログ生成**: `DlsiteCollector.cs` を実行し、`games.jsonl` と `media/` を生成します（公開ページから客観メタデータと画像を補完します）。
3. **初回移行データの Playnite 反映**: Playnite のメインメニュー → **Local Game Catalog** → **初回移行データを反映（既存作品の購入日・未設定評価等を補完）** を 1 回だけ実行します。
4. **日常の新規追加**: 新しく購入した作品の行だけを書いた差分 CSV を作成し、`--merge` 付きで `DlsiteCollector.cs` を実行した後、Playnite の通常の **ライブラリを更新** を実行します。
5. **日常の評価・整理・参照**: Playnite 上で購入順（追加日）の並び替え、評価・お気に入り・カテゴリ・タグ編集、既存 `Product page` リンクでのブラウザ起動、右クリックメニュー **インストール先フォルダを開く** を行います。
6. **AI パーソナルデータ CSV の書き出し**: Playnite のメインメニュー → **Local Game Catalog** → **AI パーソナルデータ CSV を書き出す** を実行します。

## 入力 CSV の列仕様

ID 列は `key`（無い場合は `source_id` / `dlsite_id` / `work_code` のいずれか 1 つ）が必須です。その他の列はすべて任意です（大文字・小文字を区別しません）。

| 列名（別名） | 用途・形式 |
| --- | --- |
| `source` | ストア識別子。`dlsite`、`dmm`（`fanza` は `dmm` に正規化）、`booth` 等の小文字英数字。省略時は `product_url` のホストから推定し、既定は `dlsite`。 |
| `key`（`source_id` / `dlsite_id` / `work_code`） | ストア内の作品 ID。DLsite は英字のみ大文字化（例: `RJ01041722`）。DMM は小文字化（例: `d_833343` / `silkysall_0047`、`product_url` に `cid` 等があれば空欄も可）。 |
| `purchase_date`（`purchased_at`） | 購入日。`yyyy-MM-dd`、`yyyy/MM/dd`、時刻付き、ISO-8601 を受理し、Playnite の `Added` に反映。 |
| `rating`（`stars`） | 5 段階評価（`1`〜`5`）。Playnite の `UserScore`（0〜100）へ線形写像（`★1=20, ★2=40, ★3=60, ★4=80, ★5=100`）。空欄は未評価（`null`）。 |
| `user_score` | `0`〜`100` の直接指定。`rating` と同時指定して値が食い違う場合は行エラー。 |
| `favorite` | `true` / `1` / `yes` または `false` / `0` / `no`。空欄は未指定。 |
| `categories`（`work_type`） | `;` 区切りのカテゴリ名（例: `ゲーム;特選`、`CG集`、`漫画`）。単独の `-` は無視。 |
| `tags` | `;` 区切りのタグ名。 |
| `install_directory` | インストール済み作品のフォルダパス（指定時は `IsInstalled = true` も設定）。 |
| `title`（`official_title`） | 手動／フォールバック時の作品名。 |
| `product_url`（`url`） | `http(s)` の製品 URL。`dlsite` / `dmm` 以外では必須。`dlsite` / `dmm` でも公開ページ取得に失敗した場合、`title` と両方揃っていれば CSV 情報でフォールバック可能。 |
| `developer`（`circle_name`） | 手動／フォールバック時のサークル・開発元名。 |
| `release_date` | 手動／フォールバック時の発売日（`yyyy-MM-dd` または `yyyy/MM/dd`）。 |
| `cover_image` / `background_image` | 手動／フォールバック時のローカル画像ファイルパス。存在すれば `media/<source>/<sourceId>/` へ配置。 |

> **購入元ストア情報の扱い**: Playnite 上でのストア識別には組み込みの **Source**（`DLsite` / `DMM` 等）を使用してください。ストア固有のメモや URL は **Links** または **Notes** に置き、カテゴリ・タグには購入元が判別できる独自略称等を含めないでください（AI パーソナルデータ出力では `Notes`・`Links`・`Source` を構造的に除外し、既知のストア名・ドメイン・作品 ID・URL を含むカテゴリ／タグも自動除外します）。

## カタログを作る・差分を追加する

### 初回一括生成

```text
dotnet run --file src/DlsiteCollector/DlsiteCollector.cs -- --input <migration.csv> --output <フォルダ>\games.jsonl
```

### 日常の差分追加（`--merge`）

新規購入行だけを書いた CSV を渡して `--merge` を付けます。既存 `games.jsonl` に含まれる他作品は順序を保って維持され、取得失敗時も前回成功レコードが残ります。また、差分 CSV 側で初回移行の任意列が空欄の場合、既存レコードに保存済みの初回移行項目は消えません。

```text
dotnet run --file src/DlsiteCollector/DlsiteCollector.cs -- --input <delta.csv> --output <フォルダ>\games.jsonl --merge
```

生成されるもの:

- `games.jsonl`（`schemaVersion: 1` 互換。追加の `purchaseDate`・`initialUserScore`・`initialFavorite`・`initialCategories`・`initialTags`・`initialInstallDirectory` は任意項目）。
- `media/<source>/<sourceId>/cover.<ext>`
- `media/<source>/<sourceId>/background.<ext>`（1 枚目のサンプル画像。無い場合やカバー画像と同一 URL の場合はファイルを複製せず、カタログの `backgroundImage` にカバーと同じ相対パスを入れます）。

終了コード:

- `0`: すべての行が成功した。
- `1`: 一部の行または取得が失敗した。成功した作品と前回成功レコードは書き出してある。標準エラーに行番号または作品 ID が出る。
- `2`: CSV が読めない、ID 列が不足／曖昧、正規化後の `source:sourceId` が重複している、既存カタログが壊れている、または書き込みに失敗した。この場合は既存の `games.jsonl` を置き換えない。

## 複数ストアで同一作品を購入した場合

誤統合（別エディション・続編・媒体違い）を防ぐため、タイトルによるあいまい自動統合は行わず、`dlsite:RJ...` と `dmm:d_...` を独立した ID として保持します。片方を一覧や AI データから除外したい場合は、移行 CSV から省くか、Playnite 上で **非表示（Hidden）** または **インポート除外（ImportExclusions）** に設定してください。どちらも再更新で維持され、非表示作品は AI パーソナルデータ CSV からも除外されます。

## Playnite へ入れる（ビルドと差し替え）

### スクリプトで Release ビルドして差し替える（推奨）

Playnite を起動したままでも実行できます。読み込み中の DLL は同一ボリューム上の `%APPDATA%\Playnite\Extensions-old\`（`Extensions` の外）へ移動して退避し、Release publish した 4 ファイルを配置します。

```text
dotnet run --file scripts/DeployPlaynitePlugin.cs
```

リポジトリ外から実行する場合や、インストール先を変えたい場合はオプションを指定できます。

```text
dotnet run --file scripts/DeployPlaynitePlugin.cs -- --repo <リポジトリルート> --dest <Extensions\LocalGameCatalog のパス>
```

> **重要（`CloseToTray` 環境の注意）**: Playnite の設定で `"CloseToTray": true` になっている場合、ウィンドウの `×` ボタンではプロセスが終了せず新しいプラグインが読み込まれません。差し替え後はトレイアイコンの右クリックまたはメニューから **「終了」** で完全に終了してから再起動してください。

### 初回設定と手動配置

Playnite のアドオン設定で **Local Game Catalog** を開き、次を設定します。

- **カタログ JSONL のパス**: `games.jsonl` のフルパス（必須）
- **AI パーソナルデータ CSV の出力パス**: 任意（空欄の場合は書き出し実行時に保存ダイアログを表示）

手動配置する場合は Playnite を終了してから以下を実行し、出力先の 4 ファイル（`extension.yaml`、`icon.png`、`LocalGameCatalog.PlaynitePlugin.dll`、`LocalGameCatalog.Core.dll`）を `%APPDATA%\Playnite\Extensions\LocalGameCatalog` へコピーしてください。

```text
dotnet publish src/LocalGameCatalog.PlaynitePlugin/LocalGameCatalog.PlaynitePlugin.csproj -c Release -o <出力先>
```

ログは `%APPDATA%\Playnite\extensions.log` に出力されます。

### PR #2 テストデータの片付け

PR #2 の動作確認で作成したテスト用 `catalog/`（例: `RJ01041722` のみ入ったテストカタログ）や Playnite 上のテスト作品が不要な場合は、初回移行前に Playnite 上からテスト作品を削除し、テスト用 `catalog/` を本番用カタログで置き換えるか削除してください。なお、すでに Playnite に登録済みの作品を残したままでも、**初回移行データを反映** メニューを実行すれば購入日・未設定評価・未設定お気に入り・不足分のカテゴリ／タグ・空欄のインストール先を安全に補完できます。

## 更新で変わるもの・保護されるもの

### 通常の「ライブラリを更新」（`ImportGames`）

- **新規登録作品**: 客観メタデータに加え、`purchaseDate`（`Added`）・`initialUserScore`・`initialFavorite`・`initialCategories`・`initialTags`・`initialInstallDirectory`（および `IsInstalled = true`）を反映します。
- **既存作品**: 作品名、製品ページのリンク（`Product page`）、カバー画像、背景画像、開発元、発売日、ソース名（`DLsite` / `DMM` / `FANZA` / `BOOTH` 等）のみを更新します。
- **上書きしないユーザー状態**: 追加日（`Added`）、評価（`UserScore`）、お気に入り（`Favorite`）、カテゴリ、タグ、非表示（`Hidden`）、クリア状態、プレイ時間、インストール状態、インストール先（`InstallDirectory`）、メモ（`Notes`）。移行後に評価を未評価に戻した場合やお気に入りを外した場合、タグ／カテゴリを消した場合でも、再取り込みで元に戻ることはありません。

### 明示メニュー「初回移行データを反映」（作品ごとに 1 回限り）

確認ダイアログで **はい** を選んだ場合だけ実行されます。未登録作品の追加に加え、すでに登録済みの作品（未移行のもの）へ次を補完します。処理済み（新規追加・補完済み）のカタログ ID はプラグイン設定（`MigratedGameIds`）に記録されるため、移行後に誤って再実行しても、`Added` を含むユーザーの編集や値削除を上書きしません。

- 有効な `purchaseDate` があれば `Added` を購入日で更新
- `UserScore` が未設定（`null`）のときだけ `initialUserScore` を設定
- `Favorite` が `false` かつ `initialFavorite == true` のときだけ `true` を設定
- `initialCategories` / `initialTags` は既存を消さず未登録分だけマージ
- `InstallDirectory` が空欄のときだけ `initialInstallDirectory` と `IsInstalled = true` を設定

### 個別作品の操作

- **ストアページを開く**: 既存の `Product page` リンク（`Links`）から Web ブラウザで開きます。
- **インストール先フォルダを開く**: `InstallDirectory` が設定されている作品を 1 件選択して右クリックすると表示され、存在確認の上でエクスプローラーを開きます。

## AI パーソナルデータ CSV の書き出し

Playnite のメインメニュー → **Local Game Catalog** → **AI パーソナルデータ CSV を書き出す** から出力します。

- 出力対象: `Local Game Catalog` 管理下の作品のうち、非表示（`Hidden`）でない作品。
- 形式: UTF-8（BOM なし）、LF、RFC 4180、`.tmp` 経由のアトミック置換。
- 並び順: `added_date` 昇順（空欄は末尾）→ `title` → `developer`。
- 出力列（9 列固定）:

```text
title,developer,release_date,added_date,user_score,favorite,completion_status,categories,tags
```

- 除外されるもの: `Source`、`SourceId`、`GameId`、`PluginId`、`Links`（製品 URL）、`InstallDirectory`、`CoverImage`、`BackgroundImage`、`Icon`、`Notes`、`Playtime`、`LastActivity`、および URL・ストア作品 ID（`RJ`/`VJ`/`BJ` + 数字、`d_` + 数字、`英小文字英数字_4桁以上数字` 例: `silkysall_0047`、および登録済み作品の `GameId` / `sourceId`）・`dlsite`/`dmm`/`fanza`/`booth`（全角 ASCII 含む）・登録済み `GameSource.Name` を含むカテゴリ／タグ。
- 誤上書き防止: 設定されているカタログ JSONL と同じパスを出力先に指定した場合はエラーとして拒否します。

## 確認結果

ビルド・単体／統合テスト、公開データでの実 HTTP スモーク、プラグイン配置、および実稼働 Playnite ライブラリの状態を分けて記録します。

### ビルド・テスト・発行

- `dotnet test tests/LocalGameCatalog.Tests/LocalGameCatalog.Tests.csproj --nologo`: 24 成功、0 失敗、0 スキップ（`LocalGameCatalog.Core`、DMM パーサ／マルチストア＋`--merge`、および実 `Playnite.SDK.dll` に対する `LocalCatalogPlugin` 統合テストを含む）。
- `dotnet build src/LocalGameCatalog.PlaynitePlugin/LocalGameCatalog.PlaynitePlugin.csproj --nologo`: 警告 0、エラー 0。
- `dotnet publish src/DlsiteCollector/DlsiteCollector.cs`: 成功。
- `dotnet run --file scripts/DeployPlaynitePlugin.cs`: 成功し、Release ビルド 4 ファイルを `%APPDATA%\Playnite\Extensions\LocalGameCatalog` へ配置（詳細は下記実機確認欄）。

### 公開データでの実 HTTP マルチストアスモーク

- 初回 CSV（`dlsite,RJ01041722` + `dmm,silkysall_0047`）で `succeeded=2 failed=0`（終了コード `0`）。`RJ01041722` はサンプル無しのカバー共用、`silkysall_0047` はタイトル・開発元・発売日・カバー・1 枚目サンプル背景の個別保存を確認。
- 差分 CSV（`dlsite,RJ01799631`）で `--merge` を実行し、`succeeded=1 failed=0`（終了コード `0`）。既存 2 件を保持したまま 3 件目が追記され、`RJ01799631` のカバー・1 枚目サンプル背景の個別保存を確認。検証用の一時出力は削除済み。

### Playnite 実稼働ライブラリ

- PR #2 までに公開テスト ID（`RJ01041722`）でのタイトル・カバー・背景・開発元・発売日・`Product page` リンク・タグ維持・再更新重複なし、および Playnite 起動中の `DeployPlaynitePlugin.cs` 差し替えが実機確認済み。
- 今回の自動検証では `%APPDATA%\Playnite\library` は変更していません。更新後のプラグイン再起動後の初回移行（私的 CSV の準備と **初回移行データを反映** 実行）、テスト作品（`RJ01041722`）の片付け、実インストール作品のフォルダ起動確認、および実データでの AI パーソナルデータ CSV 書き出し確認は上記手順で実施してください。
