using System;
using System.Collections.Generic;
using System.Data;
using System.Drawing;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Seamless.VisualStudio;

/// <summary>
/// Visual Studio 拡張向けの結果グリッド (D10)。
/// 共通 .NET 窓口 (ide-management-bridge) の readRows / commitRows を使い、
/// ページ分割・直接編集・行追加・削除・競合検出付き確定保存を提供する。
/// </summary>
internal sealed class SeamlessDbDataGridForm:Form{
    private enum TableRowChangeKind{Insert=0,Replace=1,Delete=2}
    private readonly SeamlessDbBridgeClient client;
    private readonly string database;
    private readonly string table;
    private readonly DataGridView grid;
    private readonly Button refreshButton;
    private readonly Button nextButton;
    private readonly Button addButton;
    private readonly Button deleteButton;
    private readonly Button saveButton;
    private readonly Label statusLabel;
    private readonly TextBox errorBox;
    private long version;
    private JToken nextCursor;
    private bool hasMore;
    private readonly List<string> columns=new List<string>();
    private readonly List<string> requiredColumns=new List<string>();
    private readonly List<RowEntry> rows=new List<RowEntry>();
    private readonly Dictionary<RowEntry,JObject> pendingChanges=new Dictionary<RowEntry,JObject>();

    private sealed class RowEntry{
        public JToken Key;
        public string Stamp;
        public JObject Values;
    }

    public SeamlessDbDataGridForm(SeamlessDbBridgeClient client,string database,string table){
        this.client=client??throw new ArgumentNullException(nameof(client));
        this.database=database??throw new ArgumentNullException(nameof(database));
        this.table=table??throw new ArgumentNullException(nameof(table));
        this.Text=database+" / "+table;
        this.Width=920;
        this.Height=540;
        this.StartPosition=FormStartPosition.CenterParent;

        var top=new FlowLayoutPanel{Dock=DockStyle.Top,Height=36,Padding=new Padding(6),WrapContents=false};
        this.refreshButton=new Button{Text="更新",AutoSize=true};
        this.nextButton=new Button{Text="次ページ",AutoSize=true,Enabled=false};
        this.addButton=new Button{Text="行追加",AutoSize=true};
        this.deleteButton=new Button{Text="選択行を削除",AutoSize=true};
        this.saveButton=new Button{Text="変更を確定",AutoSize=true,Enabled=false};
        top.Controls.AddRange(new Control[]{this.refreshButton,this.nextButton,this.addButton,this.deleteButton,this.saveButton});

        this.errorBox=new TextBox{Dock=DockStyle.Top,Height=42,Multiline=true,ReadOnly=true,Visible=false,ForeColor=Color.DarkRed};
        this.grid=new DataGridView{Dock=DockStyle.Fill,AllowUserToAddRows=false,AllowUserToDeleteRows=false,AutoSizeColumnsMode=DataGridViewAutoSizeColumnsMode.DisplayedCells};
        this.statusLabel=new Label{Dock=DockStyle.Bottom,Height=22,TextAlign=ContentAlignment.MiddleLeft,Padding=new Padding(6,0,0,0),Text="読込待ち"};

        this.Controls.Add(this.grid);
        this.Controls.Add(this.errorBox);
        this.Controls.Add(top);
        this.Controls.Add(this.statusLabel);

        this.refreshButton.Click+=async(_,__)=>await this.LoadAsync(null);
        this.nextButton.Click+=async(_,__)=>{if(this.nextCursor!=null){await this.LoadAsync(this.nextCursor);}};
        this.addButton.Click+=(_,__)=>this.AddDraftRow();
        this.deleteButton.Click+=(_,__)=>this.DeleteSelectedRow();
        this.saveButton.Click+=async(_,__)=>await this.CommitAsync();
        this.grid.CellEndEdit+=(_,e)=>this.OnCellEdited(e.RowIndex,e.ColumnIndex);
        this.grid.ClipboardCopyMode=DataGridViewClipboardCopyMode.EnableWithoutHeaderText;
        this.grid.KeyDown+=(_,e)=>{
            if(e.KeyData!=(Keys.Control|Keys.V)||this.grid.IsCurrentCellInEditMode){return;}
            e.SuppressKeyPress=true;
            try{
                if(Clipboard.ContainsText()){this.PasteCells(Clipboard.GetText());}
            }catch(System.Runtime.InteropServices.ExternalException error){this.ShowError(error.Message);}
        };
        this.Shown+=async(_,__)=>await this.LoadAsync(null);
    }

    private void ShowError(string message){
        this.errorBox.Text=message??string.Empty;
        this.errorBox.Visible=!string.IsNullOrEmpty(message);
    }

    public async Task LoadAsync(JToken cursor){
        this.ShowError(string.Empty);
        this.statusLabel.Text="読込中…";
        try{
            object request=cursor==null
                ?(object)new{database=this.database,table=this.table,limit=100}
                :new{database=this.database,table=this.table,limit=100,cursor,expectedVersion=this.version};
            var data=await this.client.RequestAsync("readRows",request);
            this.version=data.Value<long>("version");
            this.hasMore=data.Value<bool>("hasMore");
            this.nextCursor=data["nextCursor"];
            this.columns.Clear();
            this.requiredColumns.Clear();
            foreach(var col in data["columns"] as JArray??new JArray()){
                this.columns.Add(col.Type==JTokenType.Object?col.Value<string>("name"):col.ToString());
                if(col is JObject metadata&&metadata.Value<bool?>("isNullable")==false){
                    this.requiredColumns.Add(metadata.Value<string>("name"));
                }
            }
            this.rows.Clear();
            this.pendingChanges.Clear();
            this.grid.Columns.Clear();
            this.grid.Rows.Clear();
            foreach(var name in this.columns){
                // 表示行とキーを同じ添字で管理するため、表示だけの並べ替えを防ぐ。
                var index=this.grid.Columns.Add(name,name);
                this.grid.Columns[index].SortMode=DataGridViewColumnSortMode.NotSortable;
            }
            foreach(var row in data["rows"] as JArray??new JArray()){
                var values=row["values"] as JObject??new JObject();
                var entry=new RowEntry{Key=row["key"],Stamp=row.Value<string>("stamp"),Values=(JObject)values.DeepClone()};
                this.rows.Add(entry);
                var cells=this.columns.Select(name=>FormatValue(values[name])).ToArray();
                this.grid.Rows.Add(cells);
            }
            this.nextButton.Enabled=this.hasMore&&this.nextCursor!=null;
            this.saveButton.Enabled=false;
            this.statusLabel.Text="版 "+this.version+" / "+this.rows.Count+" 行"+(this.hasMore?"（続きあり）":"");
        }catch(Exception error){
            this.ShowError(error.Message);
            this.statusLabel.Text="読込失敗";
        }
    }

    private void AddDraftRow(){
        var values=new JObject();
        foreach(var name in this.columns){values[name]=JValue.CreateNull();}
        var entry=new RowEntry{Key=null,Stamp=null,Values=values};
        this.rows.Add(entry);
        this.grid.Rows.Add(this.columns.Select(_=>"null").ToArray());
        this.pendingChanges[entry]=new JObject{["table"]=this.table,["kind"]=(int)TableRowChangeKind.Insert,["values"]=values};
        this.saveButton.Enabled=true;
    }

    private void DeleteSelectedRow(){
        if(this.grid.CurrentRow==null){return;}
        var index=this.grid.CurrentRow.Index;
        if(index<0||index>=this.rows.Count){return;}
        var entry=this.rows[index];
        if(entry.Key==null){
            this.pendingChanges.Remove(entry);
            this.rows.RemoveAt(index);
            this.grid.Rows.RemoveAt(index);
            this.saveButton.Enabled=this.pendingChanges.Count!=0;
            return;
        }
        this.pendingChanges[entry]=new JObject{["table"]=this.table,["kind"]=(int)TableRowChangeKind.Delete,["key"]=entry.Key,["expectedStamp"]=entry.Stamp};
        this.grid.Rows[index].ReadOnly=true;
        this.grid.Rows[index].DefaultCellStyle.BackColor=Color.MistyRose;
        this.saveButton.Enabled=true;
    }

    private void PasteCells(string text){
        var start=this.grid.CurrentCell;
        if(start==null||text.Length==0){return;}
        var normalized=text.Replace("\r\n","\n").Replace('\r','\n');
        if(normalized.EndsWith("\n",StringComparison.Ordinal)){normalized=normalized.Substring(0,normalized.Length-1);}
        var lines=normalized.Split('\n').Select(line=>line.Split('\t')).ToArray();
        int row=start.RowIndex,column=start.ColumnIndex;
        if(row+lines.Length>this.rows.Count||lines.Any(line=>column+line.Length>this.columns.Count)
            ||Enumerable.Range(row,lines.Length).Any(i=>this.grid.Rows[i].ReadOnly)){
            this.ShowError("貼り付け先が表示範囲を超えるか、削除予定の行を含んでいます。");
            return;
        }
        this.ShowError(string.Empty);
        foreach(var line in lines){
            for(int j=0;j<line.Length;j++){
                this.grid[column+j,row].Value=line[j];
                this.OnCellEdited(row,column+j);
            }
            row++;
        }
    }

    private void OnCellEdited(int rowIndex,int columnIndex){
        if(rowIndex<0||rowIndex>=this.rows.Count||columnIndex<0||columnIndex>=this.columns.Count){return;}
        var entry=this.rows[rowIndex];
        var name=this.columns[columnIndex];
        var text=this.grid.Rows[rowIndex].Cells[columnIndex].Value?.ToString()??string.Empty;
        entry.Values[name]=ParseValue(text);
        if(entry.Key!=null&&!this.pendingChanges.ContainsKey(entry)){
            this.pendingChanges[entry]=new JObject{["table"]=this.table,["kind"]=(int)TableRowChangeKind.Replace,["key"]=entry.Key,["expectedStamp"]=entry.Stamp,["values"]=entry.Values};
        }
        this.grid.Rows[rowIndex].Cells[columnIndex].Style.BackColor=Color.LightYellow;
        this.saveButton.Enabled=true;
    }

    private async Task CommitAsync(){
        if(this.pendingChanges.Count==0){return;}
        this.ShowError(string.Empty);
        foreach(var change in this.pendingChanges.Values){
            if(!(change["values"] is JObject values)){continue;}
            foreach(var name in this.requiredColumns){
                if(values[name]?.Type!=JTokenType.Null){continue;}
                this.ShowError("列「"+name+"」には NULL を保存できません。値を入力してください。");
                return;
            }
        }
        try{
            var batch=new{
                database=this.database,
                expectedVersion=this.version,
                operationId=Guid.NewGuid(),
                changes=this.pendingChanges.Values.ToArray()
            };
            var result=await this.client.RequestAsync("commitRows",batch);
            this.statusLabel.Text="確定しました ("+result.Value<int>("changedRows")+" 行)";
            await this.LoadAsync(null);
        }catch(Exception error){
            this.ShowError(error.Message);
            this.statusLabel.Text="確定失敗";
        }
    }

    private static string FormatValue(JToken token){
        if(token==null||token.Type==JTokenType.Null){return "null";}
        if(token.Type==JTokenType.String){return token.Value<string>();}
        return token.ToString(Formatting.None);
    }

    private static JToken ParseValue(string text){
        var trimmed=(text??string.Empty).Trim();
        if(trimmed.Length==0||string.Equals(trimmed,"null",StringComparison.OrdinalIgnoreCase)){
            return JValue.CreateNull();
        }
        try{return JToken.Parse(trimmed);}catch{return new JValue(text);}
    }
}
