using Shared.UI.Core;

namespace Shared.UI.Widgets;

internal sealed class ProgressTimelineView:Grid{
    private readonly Label remaining=Value();
    private readonly Label known=Value();
    private readonly Label completed=Value();
    private readonly Label elapsed=new(){FontSize=11,TextColor=Color.FromArgb("#245F48")};
    private readonly Label total=Value();
    private readonly Label details=new(){FontSize=11,LineBreakMode=LineBreakMode.TailTruncation};
    private readonly Label remainingHeading=new(){FontSize=11,VerticalTextAlignment=TextAlignment.Center};
    private readonly Label completedHeading=new(){FontSize=11,VerticalTextAlignment=TextAlignment.Center};
    private readonly TimelineTrack scale=new(true);
    private readonly TimelineTrack knownTrack=new(false);
    private readonly TimelineTrack completedTrack=new(false);
    private readonly System.Diagnostics.Stopwatch clock=new();
    private readonly List<ProgressStage> stages=[];
    private double stageStarted;
    private bool running;
    private bool paused;
    private bool planKnown;
    private string detail="";
    private int generation;

    internal ProgressTimelineView(){
        this.ColumnSpacing=6;
        this.RowSpacing=2;
        this.ColumnDefinitions.Add(new(GridLength.Auto));
        this.ColumnDefinitions.Add(new(GridLength.Star));
        this.ColumnDefinitions.Add(new(GridLength.Auto));
        for(var i=0;i<5;i++){this.RowDefinitions.Add(new(GridLength.Auto));}
        this.AddRow(0,this.remainingHeading,this.scale,this.remaining);
        this.AddRow(1,new Label{Text="処理量確定率",FontSize=11,VerticalTextAlignment=TextAlignment.Center},this.knownTrack,this.known);
        this.AddRow(2,this.completedHeading,this.completedTrack,this.completed);
        this.Add(this.elapsed,0,3);
        this.Add(this.total,1,3);
        SetColumnSpan((BindableObject)this.total,2);
        this.Add(this.details,0,4);
        SetColumnSpan((BindableObject)this.details,3);
        this.IsVisible=false;
    }

    internal void Show(ProgressSnapshot snapshot,ProgressOutcome outcome,string detail,bool elapsedKnown=true,
        double? stageFraction=null,ProgressSnapshot? stageTime=null){
        this.IsVisible=true;
        var hasStageEstimate=stageTime?.RemainingSeconds is not null;
        this.remainingHeading.Text=hasStageEstimate?"工程の推定残り":"推定残り時間";
        this.completedHeading.Text=stageFraction.HasValue?"工程進捗率":"処理進捗率";
        this.remaining.Text=Duration(hasStageEstimate?stageTime!.RemainingSeconds:snapshot.RemainingSeconds);
        this.known.Text=Ratio(snapshot.KnownFraction);
        this.completed.Text=Ratio(stageFraction??snapshot.CompletedFraction);
        this.elapsed.Text="実測済み "+Duration(elapsedKnown?snapshot.ElapsedSeconds:null);
        this.total.Text=(outcome==ProgressOutcome.Succeeded?"実測総時間 ":hasStageEstimate?"工程の推定時間 ":"推定総時間 ")+
            Duration(elapsedKnown?(hasStageEstimate?stageTime!.TotalSeconds:snapshot.TotalSeconds):null);
        this.details.Text=detail;
        this.details.IsVisible=!string.IsNullOrEmpty(detail);
        this.scale.Update(null,snapshot.Boundaries);
        this.knownTrack.Update(snapshot.KnownFraction,snapshot.Boundaries);
        this.completedTrack.Update(stageFraction??snapshot.CompletedFraction,snapshot.Boundaries);
    }

    internal int Start(string detail){
        var run=++this.generation;
        this.running=true;
        this.paused=false;
        this.planKnown=false;
        this.stages.Clear();
        this.clock.Restart();
        this.detail=detail;
        this.Refresh(ProgressOutcome.Running);
        this.Dispatcher.StartTimer(TimeSpan.FromMilliseconds(250),()=>{
            if(!this.running||this.generation!=run){return false;}
            if(!this.paused){this.Refresh(ProgressOutcome.Running);}
            return true;
        });
        return run;
    }

    internal void Report(int run,string name,long? completed,long? total,string? unit,string detail,bool planKnown=false){
        if(!this.running||this.generation!=run){return;}
        var now=this.clock.Elapsed.TotalSeconds;
        if(this.stages.Count==0||this.stages[^1].Name!=name){
            if(this.stages.Count>0){this.stages[^1]=this.stages[^1] with{ElapsedSeconds=now-this.stageStarted,Finished=true};}
            this.stages.Add(new(name,completed,total,unit,0,false));
            this.stageStarted=now;
        }else{
            this.stages[^1]=new(name,completed,total,unit,now-this.stageStarted,false);
        }
        this.detail=detail;
        this.planKnown=planKnown;
        this.Refresh(this.paused?ProgressOutcome.Paused:ProgressOutcome.Running);
    }

    internal void SetPaused(int run,bool paused){
        if(!this.running||this.generation!=run||this.paused==paused){return;}
        this.paused=paused;
        if(paused){this.clock.Stop();}else{this.clock.Start();}
        this.Refresh(paused?ProgressOutcome.Paused:ProgressOutcome.Running);
    }

    internal void Finish(int run,ProgressOutcome outcome,string detail){
        if(!this.running||this.generation!=run){return;}
        this.running=false;
        this.clock.Stop();
        var now=this.clock.Elapsed.TotalSeconds;
        if(this.stages.Count>0){this.stages[^1]=this.stages[^1] with{ElapsedSeconds=now-this.stageStarted,Finished=outcome==ProgressOutcome.Succeeded};}
        this.detail=detail;
        this.Refresh(outcome);
    }

    private void Refresh(ProgressOutcome outcome){
        var now=this.clock.Elapsed.TotalSeconds;
        ProgressStage? current=null;
        if(this.stages.Count>0&&!this.stages[^1].Finished){
            current=this.stages[^1] with{ElapsedSeconds=now-this.stageStarted};
            this.stages[^1]=current;
        }
        var snapshot=ProgressTimeline.Calculate(now,outcome,this.stages,this.planKnown);
        if(snapshot.CompletedFraction is null&&outcome is ProgressOutcome.Running or ProgressOutcome.Paused&&
            current is{Completed:long done,Total:long total,Unit:not null}&&total>0){
            this.Show(snapshot,outcome,this.detail,stageFraction:Math.Clamp((double)done/total,0,1),
                stageTime:ProgressTimeline.CalculateCurrentStage(current));
            return;
        }
        this.Show(snapshot,outcome,this.detail);
    }

    private void AddRow(int row,Label label,GraphicsView track,Label value){
        this.Add(label,0,row);
        this.Add(track,1,row);
        this.Add(value,2,row);
    }

    private static Label Value()=>new(){FontSize=11,HorizontalTextAlignment=TextAlignment.End,VerticalTextAlignment=TextAlignment.Center};
    private static string Ratio(double? fraction)=>fraction is double value?$"{value:P0}":"未確定";
    private static string Duration(double? seconds)=>seconds is double value?$"{Math.Ceiling(value):N0}秒":"未確定";

    private sealed class TimelineTrack:GraphicsView,IDrawable{
        private readonly bool scale;
        private double? fraction;
        private IReadOnlyList<ProgressBoundary> boundaries=[];

        internal TimelineTrack(bool scale){
            this.scale=scale;
            this.Drawable=this;
            this.HeightRequest=scale?15:8;
            this.VerticalOptions=LayoutOptions.Center;
        }

        internal void Update(double? fraction,IReadOnlyList<ProgressBoundary> boundaries){
            this.fraction=fraction;
            this.boundaries=boundaries;
            this.Invalidate();
        }

        public void Draw(ICanvas canvas,RectF rect){
            if(!this.scale){
                canvas.FillColor=Color.FromArgb("#CFDED7");
                canvas.FillRectangle(rect);
                if(this.fraction is double ratio){
                    canvas.FillColor=Color.FromArgb("#2C7864");
                    canvas.FillRectangle(rect.X,rect.Y,rect.Width*(float)ratio,rect.Height);
                }
            }
            var foreground=Color.FromArgb("#254B40");
            canvas.StrokeColor=foreground;
            canvas.FontColor=foreground;
            canvas.FontSize=9;
            float nextLabel=0;
            foreach(var boundary in this.boundaries){
                var position=rect.X+rect.Width*(float)boundary.Fraction;
                if(this.scale){
                    if(position<nextLabel||position+15>rect.Right){continue;}
                    canvas.DrawString($"{Math.Ceiling(boundary.Seconds):N0}s",position,rect.Bottom-2,HorizontalAlignment.Center);
                    nextLabel=position+30;
                }else{
                    canvas.DrawLine(position,rect.Top,position,rect.Bottom);
                }
            }
        }
    }
}
