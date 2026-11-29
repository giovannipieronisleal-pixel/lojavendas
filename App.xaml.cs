namespace lojavendas
{
    public partial class App : Application
    {
        private readonly AppShell _appShell;

        public App(AppShell appShell)
        {
            InitializeComponent();
            // O visual do app foi desenhado só para o tema claro. Sem isso, celulares em modo escuro
            // trocam as cores padrão (texto branco em campos brancos, fundo preto etc.).
            UserAppTheme = AppTheme.Light;
            _appShell = appShell;
        }

        protected override Window CreateWindow(IActivationState? activationState)
        {
            var window = new Window(_appShell)
            {
                Title = "Sua Loja",
                // Tamanho mínimo no Windows para a interface não se desmontar em janelas minúsculas.
                MinimumWidth = 360,
                MinimumHeight = 560
            };

            window.Stopped += OnWindowStoppedOrDestroying;
            window.Destroying += OnWindowStoppedOrDestroying;
            return window;
        }

        protected override void OnSleep()
        {
            base.OnSleep();
            SignOutIfNeeded();
        }

        private void OnWindowStoppedOrDestroying(object? sender, EventArgs e) =>
            SignOutIfNeeded();

        private void SignOutIfNeeded()
        {
            if (_appShell.SuppressAutoSignOut ||
                _appShell.KeepSignedIn ||
                _appShell.CurrentEmployee is null)
            {
                return;
            }

            _ = _appShell.Dispatcher.DispatchAsync(async () =>
            {
                if (!_appShell.SuppressAutoSignOut &&
                    !_appShell.KeepSignedIn &&
                    _appShell.CurrentEmployee is not null)
                {
                    await _appShell.SignOutAsync();
                }
            });
        }
    }
}
