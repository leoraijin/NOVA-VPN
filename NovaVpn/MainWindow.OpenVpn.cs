using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;

namespace NovaVpn;

public sealed partial class MainWindow
{
    private bool openVpnDialog;
    private bool openVpnStopUnconfirmed;

    // Sticky for this desktop lifetime. A later successful session cannot prove the prior exit.
    private void CloseOpenVpnSession(OpenVpnSession owned)
    {
        if (owned == null) return;
        try { owned.Dispose(); }
        finally { if (!owned.StopConfirmed) openVpnStopUnconfirmed = true; }
    }
    private Button OpenVpnButton()
    {
        var b=SmallButton("OpenVPN");
        b.Name="OpenVpnProfiles";
        b.ToolTip="Импорт .ovpn и подключение через OpenVPN Community";
        b.Margin=new Thickness(0,6,8,0);
        b.Click+=delegate { ShowOpenVpn(null); };
        return b;
    }

    private void ShowOpenVpn(string file)
    {
        if(snapshotMode || closing || openVpnDialog)return;
        using var transition = core.Updates.TryBeginTransition();
        if (transition == null) return;
        openVpnDialog=true;
        try { OpenVpnDialog(file); }
        catch(Exception){Toast("Не удалось открыть хранилище OpenVPN. Сохранённые профили не изменены.",Warning);}
        finally {openVpnDialog=false;}
    }

    private void OpenVpnDialog(string file)
    {
        var vault=new OpenVpnCatalog(StateStore.DirectoryPath);
        var profiles=vault.Load();
        var palette=ThemePalette.Create(state.Visual);
        var window=new Window {Owner=this, Title="NOVA VPN · OpenVPN", Width=Math.Min(570,SystemParameters.WorkArea.Width),
            Height=Math.Min(600,SystemParameters.WorkArea.Height),WindowStartupLocation=WindowStartupLocation.CenterOwner,
            Background=new SolidColorBrush(palette.Bg),Foreground=new SolidColorBrush(palette.Text),FontFamily=FontFamily};
        var layout=new StackPanel {Margin=new Thickness(22)};
        window.Content=new ScrollViewer {Content=layout,VerticalScrollBarVisibility=ScrollBarVisibility.Auto};
        TextBlock Label(string value,int size=14){
            var block=new TextBlock {Text=value,FontSize=size,TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,8,0,6)};
            layout.Children.Add(block);return block;
        }
        Label("OpenVPN",24);
        Label("Отдельное подключение. Маршруты и DNS может назначить сервер. Правила NOVA для сайтов и программ, несколько VPN и защита от обрыва здесь не действуют.");
        var list=new ComboBox {MinHeight=36,VerticalContentAlignment=VerticalAlignment.Center,Margin=new Thickness(0,10,0,8)};
        layout.Children.Add(list);
        var row=new WrapPanel();
        layout.Children.Add(row);
        Button Action(string label,WrapPanel parent){
            var b=SmallButton(label); b.Margin=new Thickness(0,0,8,6);parent.Children.Add(b);return b;
        }
        var add=Action("Импорт .ovpn",row);
        var remove=Action("Удалить",row);
        var link=Action("Скачать OpenVPN ↗",row);
        link.Click+=delegate{
            try{System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(OpenVpnSession.Download){UseShellExecute=true});}
            catch{MessageBox.Show(window,OpenVpnSession.Download,"OpenVPN Community");}
        };
        var userLabel=Label("Логин");
        var user=new TextBox {MinHeight=32,MaxLength=120};
        layout.Children.Add(user);
        var passLabel=Label("Пароль · не сохраняется");
        var password=new PasswordBox {MinHeight=32,MaxLength=120};
        layout.Children.Add(password);
        var status=Label("",15);
        var buttons=new WrapPanel {Margin=new Thickness(0,10,0,8)};
        layout.Children.Add(buttons);
        var toggle=Action("Подключить",buttons);
        toggle.MinWidth=145;
        var close=Action("Закрыть",buttons);
        Label("Пока окно открыто, подключением управляет OpenVPN. При закрытии окна туннель отключится. Файлы хранятся отдельно под защитой Windows и не входят в экспорт NOVA.",13);
        OpenVpnSession session=null;
        bool busy=false;
        var timer=new DispatcherTimer {Interval=TimeSpan.FromMilliseconds(500)};
        void Refresh(){
            var profile=list.SelectedItem as OpenVpnProfile;
            var auth=profile?.RequiresPassword==true?Visibility.Visible:Visibility.Collapsed;
            userLabel.Visibility=user.Visibility=passLabel.Visibility=password.Visibility=auth;
            list.IsEnabled=add.IsEnabled=user.IsEnabled=password.IsEnabled=!busy && session==null;
            remove.IsEnabled=list.IsEnabled && profile!=null;
            toggle.IsEnabled=!busy && profile!=null;
            toggle.Content=session==null?"Подключить":"Отключить";
            close.IsEnabled=!busy;
        }
        list.SelectionChanged+=delegate{password.Clear();user.Clear();Refresh();};
        foreach(var p in profiles.Values)list.Items.Add(p);
        if(list.Items.Count>0)list.SelectedIndex=0;
        status.Text=list.Items.Count==0?"Выберите .ovpn со встроенными сертификатами.": "Готово к подключению.";
        void Import(string path){
            try{
                var profile=OpenVpnProfile.FromFile(path);
                var existing=profiles.Values.FirstOrDefault(x=>x.Config==profile.Config);
                if(existing!=null){status.Text="Профиль уже сохранён. Выбор не изменён.";return;}
                if(MessageBox.Show(window,"Сохранить профиль "+profile.Endpoint+"?\n"+(profile.RequiresPassword?"Понадобятся логин и временный пароль.":"Используются встроенные сертификаты.")+"\nПодключение запускается отдельно.",
                    "Импорт OpenVPN",MessageBoxButton.YesNo,MessageBoxImage.Question,MessageBoxResult.No)!=MessageBoxResult.Yes)return;
                profiles.Add(vault.Save(profile),profile);
                list.Items.Add(profile);if(list.SelectedItem==null)list.SelectedItem=profile;
                status.Text="Профиль сохранён.";
            }catch(FormatException e){status.Text=e.Message;}
            catch{status.Text="Не удалось прочитать или сохранить .ovpn.";}
        }
        add.Click+=delegate{
            var picker=new OpenFileDialog{Filter="OpenVPN (*.ovpn)|*.ovpn",CheckFileExists=true};
            if(picker.ShowDialog(window)==true) Import(picker.FileName);
        };
        remove.Click+=delegate{
            if(list.SelectedItem is OpenVpnProfile p && MessageBox.Show(window,"Удалить выбранный профиль OpenVPN?",
                "OpenVPN",MessageBoxButton.YesNo,MessageBoxImage.Question,MessageBoxResult.No)==MessageBoxResult.Yes){
                try{string path=profiles.First(x=>x.Value==p).Key;File.Delete(path);profiles.Remove(path);list.Items.Remove(p);
                    if(list.Items.Count>0)list.SelectedIndex=0;status.Text="Профиль удалён.";}
                catch{status.Text="Не удалось удалить профиль.";}
            }
        };
        async Task Stop(){
            busy=true;timer.Stop();Refresh();status.Text="Отключение…";
            var owned=session;
            try{
                await Task.Run(()=>CloseOpenVpnSession(owned));
                status.Text=owned.StopConfirmed ? "Отключено." : "Не удалось подтвердить остановку OpenVPN.";
            }
            finally{session=null;busy=false;Refresh();}
        }
        toggle.Click+=async delegate{
            if(busy)return;
            if(session!=null){await Stop();return;}
            if(!CanRestoreFullState()||connectionRequested||core.Status==CoreStatus.Connected||core.Status==CoreStatus.Connecting){
                status.Text="Сначала отключите обычный VPN, Zapret и активные режимы NOVA.";return;
            }
            var profile=(OpenVpnProfile)list.SelectedItem;
            string login=user.Text,secret=password.Password;password.Clear();
            busy=true;Refresh();status.Text="Запуск OpenVPN…";
            var attempt=new OpenVpnSession();
            try{
                await Task.Run(()=>attempt.Start(profile,login,secret));
                session=attempt;timer.Start();
            }catch(Exception e){
                CloseOpenVpnSession(attempt);
                status.Text=e is FormatException || e is TunnelLeaseBusyException || e.Message==OpenVpnSession.Required ?
                    e.Message : "Запуск OpenVPN не удался. Проверьте установку движка.";
            }finally{secret=null;login=null;busy=false;Refresh();}
        };
        timer.Tick+=delegate{
            if(session==null || busy)return;
            status.Text=session.Status;
            if(!session.Running){timer.Stop();CloseOpenVpnSession(session);session=null;Refresh();}
        };
        close.Click+=delegate{window.Close();};
        window.Closing+=async (_,args)=>{
            if(busy){args.Cancel=true;return;}
            if(session!=null){args.Cancel=true;await Stop();await window.Dispatcher.InvokeAsync(new System.Action(window.Close));}
        };
        if(file!=null)window.ContentRendered+=delegate{var path=file;file=null;if(path!=null)Import(path);};
        Refresh();
        try{window.ShowDialog();}finally{timer.Stop();CloseOpenVpnSession(session);password.Clear();}
    }
}
