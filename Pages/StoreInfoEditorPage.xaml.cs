using lojavendas.Models;
using lojavendas.Services;

namespace lojavendas.Pages;

public partial class StoreInfoEditorPage : ContentPage
{
    private readonly TaskCompletionSource<StoreProfile?> _completion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public StoreInfoEditorPage(StoreProfile current)
    {
        InitializeComponent();
        StoreNameEntry.Text = current.Name;
        LegalNameEntry.Text = current.LegalName;
        CnpjEntry.Text = current.FormattedCnpj;
        StateRegistrationEntry.Text = current.StateRegistration;
        MunicipalRegistrationEntry.Text = current.MunicipalRegistration;
        PhoneEntry.Text = current.Phone;
        AddressEntry.Text = current.Address;
        CityStateEntry.Text = current.CityState;
        FooterMessageEntry.Text = current.FooterMessage;
    }

    public Task<StoreProfile?> Completion => _completion.Task;

    private async void OnSaveClicked(object? sender, EventArgs e)
    {
        ErrorLabel.IsVisible = false;
        try
        {
            var saved = StoreProfileService.Save(new StoreProfile
            {
                Name = StoreNameEntry.Text ?? string.Empty,
                LegalName = LegalNameEntry.Text ?? string.Empty,
                Cnpj = CnpjEntry.Text ?? string.Empty,
                StateRegistration = StateRegistrationEntry.Text ?? string.Empty,
                MunicipalRegistration = MunicipalRegistrationEntry.Text ?? string.Empty,
                Phone = PhoneEntry.Text ?? string.Empty,
                Address = AddressEntry.Text ?? string.Empty,
                CityState = CityStateEntry.Text ?? string.Empty,
                FooterMessage = FooterMessageEntry.Text ?? string.Empty
            });

            _completion.TrySetResult(saved);
            await Navigation.PopModalAsync();
        }
        catch (ArgumentException exception)
        {
            ErrorLabel.Text = exception.Message;
            ErrorLabel.IsVisible = true;
        }
        catch (Exception)
        {
            ErrorLabel.Text = "Não foi possível salvar as informações da loja.";
            ErrorLabel.IsVisible = true;
        }
    }

    private async void OnCancelClicked(object? sender, EventArgs e)
    {
        _completion.TrySetResult(null);
        await Navigation.PopModalAsync();
    }
}
