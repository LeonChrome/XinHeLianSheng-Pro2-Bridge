using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Button = System.Windows.Controls.Button;

namespace Y700Switch2V60Viiper;

public partial class MainWindow
{
    private void CloseHdTrial(object sender, RoutedEventArgs e) => (DataContext as MainViewModel)?.CancelHdTrial();
    private void HdTrialVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is false) (DataContext as MainViewModel)?.CancelHdTrial();
    }

    // All route motion is transient. Changing transport does not start a background scan timer.
    private bool CanAnimateRoute => IsVisible && WindowState != WindowState.Minimized &&
        SystemParameters.ClientAreaAnimation && HomeFlow.IsVisible;

    private static DoubleAnimation RouteMotion(double from, double to, int milliseconds, int delay = 0) =>
        new(from, to, TimeSpan.FromMilliseconds(milliseconds))
        {
            BeginTime = TimeSpan.FromMilliseconds(delay),
            FillBehavior = FillBehavior.Stop,
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };

    private void HomeRoute_Hover(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!CanAnimateRoute || sender is not Button button ||
            button.Template.FindName("RouteContent",button) is not FrameworkElement icon) return;
        var lift = new TranslateTransform();
        icon.RenderTransform = lift;
        var motion = RouteMotion(0,-2.5,120);
        motion.AutoReverse = true;
        lift.BeginAnimation(TranslateTransform.YProperty,motion);
    }

    private void HomeRoute_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button chosen || !CanAnimateRoute || chosen.Tag is true) return;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded,new Action(()=>
        {
            if (!CanAnimateRoute) return;
            if (chosen == UseUsbButton || chosen == UseWirelessButton)
            {
                SlideStage(FirstArrow,ModelStage,0);
                SlideStage(SecondArrow,DestinationStage,70);
            }
            else if (chosen == UsePro1Button || chosen == UsePro2Button || chosen == DualRadioOptionsButton)
                SlideStage(SecondArrow,DestinationStage,0);
            if (chosen == DualRadioOptionsButton || !chosen.IsVisible ||
                chosen.Template.FindName("RouteContent",chosen) is not FrameworkElement icon) return;
            var motion = new ScaleTransform();
            icon.RenderTransform = motion;
            motion.BeginAnimation(ScaleTransform.ScaleXProperty,RouteMotion(.86,1,205));
            motion.BeginAnimation(ScaleTransform.ScaleYProperty,RouteMotion(.86,1,205));
        }));
    }

    private static void SlideStage(FrameworkElement arrow, FrameworkElement step, int delay)
    {
        var translate = new TranslateTransform();
        arrow.RenderTransform = translate;
        var pulse = RouteMotion(-4,4,135,delay);
        pulse.AutoReverse = true;
        translate.BeginAnimation(TranslateTransform.XProperty,pulse);
        arrow.BeginAnimation(OpacityProperty,RouteMotion(.3,1,210,delay));
        var stepOffset = new TranslateTransform();
        step.RenderTransform = stepOffset;
        stepOffset.BeginAnimation(TranslateTransform.XProperty,RouteMotion(-5,0,235,delay));
        step.BeginAnimation(OpacityProperty,RouteMotion(.72,1,220,delay));
    }
}
