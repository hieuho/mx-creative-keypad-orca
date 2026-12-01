namespace Loupedeck.OmpDeckPlugin
{
    using System;
    using System.Collections.Generic;
    using System.Linq;

    // The explicit version of the Model key: every model as a key, the one in use marked. Press one
    // and it is sent to the target session (as /deck-model), and the folder closes.
    public class ModelsFolder : PluginDynamicFolder
    {
        private volatile Boolean _open;
        private volatile String _flash;
        private String _layout = "";

        public ModelsFolder()
        {
            this.DisplayName = "Models";
            this.GroupName = "omp";
        }

        public override PluginDynamicFolderNavigation GetNavigationArea(DeviceType deviceType) =>
            PluginDynamicFolderNavigation.ButtonArea;

        public override Boolean Activate()
        {
            this._open = true;
            SessionStore.Instance.Changed += this.OnChanged;
            DeckConfig.Changed += this.OnChanged;
            return base.Activate();
        }

        public override Boolean Deactivate()
        {
            this._open = false;
            SessionStore.Instance.Changed -= this.OnChanged;
            DeckConfig.Changed -= this.OnChanged;
            return base.Deactivate();
        }

        private void OnChanged(Object sender, EventArgs e)
        {
            if (!this._open)
            {
                return;
            }

            // The list itself comes from the sessions, so a new model is a new key.
            var layout = String.Join(",", ModelCatalog.All.Select(m => m.Id));
            if (layout != this._layout)
            {
                this._layout = layout;
                this.ButtonActionNamesChanged();
            }

            this.CommandImageChanged("who");
            for (var i = 0; i < ModelCatalog.All.Count; i++)
            {
                this.CommandImageChanged($"m:{i}");
            }
        }

        // First key says whose model this is; the rest are the choices.
        public override IEnumerable<String> GetButtonPressActionNames(DeviceType deviceType)
        {
            var models = ModelCatalog.All;
            this._layout = String.Join(",", models.Select(m => m.Id));
            return new[] { "who" }.Concat(models.Select((_, i) => $"m:{i}")).Select(p => this.CreateCommandName(p)).ToList();
        }

        private static ModelDef Lookup(String actionParameter)
        {
            var models = ModelCatalog.All;
            return actionParameter != null && actionParameter.StartsWith("m:", StringComparison.Ordinal)
                && Int32.TryParse(actionParameter.Substring(2), out var i) && i >= 0 && i < models.Count
                    ? models[i]
                    : null;
        }

        public override void RunCommand(String actionParameter)
        {
            var session = Deck.ModelTarget;
            if (actionParameter == "who")
            {
                Deck.Focus(session);
                return;
            }

            var model = Lookup(actionParameter);
            if (model == null || session == null)
            {
                return;
            }

            this._flash = actionParameter;
            this.CommandImageChanged(actionParameter);
            var sent = model.Is(session.Model) || Deck.SwitchModel(session, model.Id);
            System.Threading.Tasks.Task.Delay(300).ContinueWith(_ =>
            {
                this._flash = null;
                this.CommandImageChanged(actionParameter);
                if (sent)
                {
                    try
                    {
                        this.Close();
                    }
                    catch (Exception ex)
                    {
                        PluginLog.Warning($"could not close the models folder: {ex.Message}");
                    }
                }
            });
        }

        public override BitmapImage GetButtonImage(PluginImageSize imageSize) => TileRenderer.FolderKey("Models", "Models", imageSize);

        public override String GetButtonDisplayName(PluginImageSize imageSize) => "";

        public override BitmapImage GetCommandImage(String actionParameter, PluginImageSize imageSize)
        {
            var session = Deck.ModelTarget;
            if (actionParameter == "who")
            {
                if (session == null)
                {
                    return TileRenderer.Message("No session", "press a session tile first", imageSize);
                }

                var note = session.State is "busy" or "attention" ? $"{session.State} - wait" : "press to go there";
                return TileRenderer.Message(session.Project, note, imageSize);
            }

            var model = Lookup(actionParameter);
            return model == null
                ? TileRenderer.Dark(imageSize)
                : TileRenderer.ModelChoice(model, session != null && model.Is(session.Model), this._flash == actionParameter, imageSize);
        }

        public override String GetCommandDisplayName(String actionParameter, PluginImageSize imageSize) => "";
    }
}
