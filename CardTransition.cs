using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;

namespace PlayDock {
// Blur just the cover so the text and controls stay sharp as they slide in.
internal sealed class CardTransition {
    readonly Grid tile;
    readonly FrameworkElement art, caption, info;
    readonly TranslateTransform lift=new TranslateTransform(0,54);
    bool expanded,hover,menuOpen;

    internal CardTransition(ContentPresenter host,Grid root){
        tile=root;
        tile.Tag=this;
        var template=host.ContentTemplate;
        art=(FrameworkElement)template.FindName("CardArt",host);
        caption=(FrameworkElement)template.FindName("CaptionShade",host);
        info=(FrameworkElement)template.FindName("CardInfo",host);
        info.RenderTransform=lift;
        hover=tile.IsMouseOver;
        tile.MouseEnter+=(s,e)=>{hover=true;SetState(true);};
        tile.MouseLeave+=(s,e)=>{hover=false;SetState(true);};
        var play=(Button)template.FindName("CardPlay",host);
        tile.KeyDown+=(s,e)=>{
            if(!e.IsRepeat && tile.IsKeyboardFocused && (e.Key==Key.Enter||e.Key==Key.Space)){
                e.Handled=true;
                if(play.IsEnabled)play.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }
        };
        SetState(true);
    }

    internal static CardTransition ForButton(Button button){
        var host=button.TemplatedParent as ContentPresenter;
        if(host==null||VisualTreeHelper.GetChildrenCount(host)==0)return null;
        var root=VisualTreeHelper.GetChild(host,0) as Grid;
        return root==null?null:root.Tag as CardTransition;
    }
    internal void SetMenuOpen(bool open){
        menuOpen=open;
        // Settle the button before the flyout measures its anchor.
        SetState(!open);
    }
    internal void FocusCard(){tile.Focus();}

    void SetState(bool animate){
        bool reveal=hover||menuOpen;
        if(animate&&reveal==expanded)return;
        expanded=reveal;
        var blur=art.Effect as BlurEffect;
        if(blur==null)
            art.Effect=blur=new BlurEffect{Radius=0,KernelType=KernelType.Gaussian,RenderingBias=RenderingBias.Quality};

        int ms=animate?(reveal?360:230):0;
        info.IsHitTestVisible=reveal;
        Tween(caption,UIElement.OpacityProperty,reveal?0:1,reveal?ms/3:ms);
        Tween(info,UIElement.OpacityProperty,reveal?1:0,ms*9/10);
        Tween(lift,TranslateTransform.YProperty,reveal?0:Math.Min(68,tile.ActualHeight*.34),ms);
        Tween(blur,BlurEffect.RadiusProperty,reveal?14:0,ms,()=>{
            if(!expanded&&art.Effect==blur)art.Effect=null;
        });
    }

    // Start from the current interpolated value even when the pointer reverses
    // mid-transition. Keep the base value at the target after the clock stops.
    static void Tween(DependencyObject target,DependencyProperty prop,double end,int ms,Action done=null){
        var animatable=(IAnimatable)target;
        double current=(double)target.GetValue(prop);
        if(ms==0){
            target.SetValue(prop,end);
            animatable.BeginAnimation(prop,null);
            if(done!=null)done();
            return;
        }
        var motion=new DoubleAnimation(current,end,TimeSpan.FromMilliseconds(ms)){
            FillBehavior=FillBehavior.HoldEnd,
            EasingFunction=new QuadraticEase{EasingMode=EasingMode.EaseOut}
        };
        motion.Completed+=(s,e)=>{
            if((double)target.GetValue(prop)!=end)return;
            target.SetValue(prop,end);
            animatable.BeginAnimation(prop,null);
            if(done!=null)done();
        };
        animatable.BeginAnimation(prop,motion,HandoffBehavior.SnapshotAndReplace);
    }
}
}
