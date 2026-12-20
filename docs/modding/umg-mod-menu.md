# Интеграция с ванильным UMG-меню и Mod Configuration Menu (MCM)

Longhouse интегрирует меню модов непосредственно в **ванильный UI Medieval Dynasty (Unreal Engine 4.27)**, используя оригинальные Blueprint-префабы игры вместо сторонних шрифтов или чужеродных окон.

---

## 1. Ванильные UMG-префабы Medieval Dynasty (UE 4.27)

При построении кнопки **«Моды»** и экрана настроек модов (MCM) нативное ядро (`native/src/umg_menu.cpp`) переиспользует следующие классы и свойства из `WidgetTree` игры:

| UMG-класс | Назначение в Longhouse | Ключевые `FProperty` и контейнеры |
|---|---|---|
| `UI_MainMenu_C`<br>(`/Game/Blueprints/UI/MainMenu/UI_MainMenu.UI_MainMenu_C`) | Главное меню игры | `CanvasPanel_0`, `MainBorder`, `Main` (`VerticalBox`), `btn_Credits`, `UI_NewsfeedPanel`, `UI_SocialPanel` |
| `UI_GameMenu_C` | Меню паузы (внутри игры) | `MainView`, `Main` (`VerticalBox`), `btn_Settings` (шаблон стиля) |
| `UI_SocialPanel` (свойство на `UI_MainMenu_C`) | Панель соцсетей (Discord / Steam / Facebook) | `Slot` (`UCanvasPanelSlot` — источник `Anchors`, `Alignment`, `Position`) |
| `UI_MenuButton_C`<br>(`/Game/Blueprints/UI/MainMenu/UI_MenuButton.UI_MenuButton_C`) | Префаб кнопки главного меню и левой колонки | `TextField` (`UTextBlock`), `Text` (`FText`), `SelectedColorText`, `UnSelectedColorText`, `Justification` |
| `UI_OptionsVerticalMenu_C` | Ванильное двухколоночное меню настроек | `Main` (`VerticalBox` — левая колонка), `GameSettingsPanel` (`ScrollBox` — правая колонка), `WidgetSwitcher` |
| `UI_HorizontalOptionButton_Checkbox_C` | Строка настройки типа `bool` (переключатель) | `TextLeft`, `TextLeftObject` (`UTextBlock`), `CheckBox` (`UCheckBox`) |
| `UI_HorizontalOptionButton_Slider_C` | Строка настройки типа `float` (ползунок) | `TextLeft`, `TextLeftObject`, `MinSliderValue`, `MaxSliderValue`, `StepSize`, `ValueSlider` (`USlider`), `txt_SliderValue` |
| `UI_HorizontalOptionButton_C` | Строка настройки типа `Dropdown` (выбор из списка) и `String` (текст / пароль) | `TextLeft` / `TextLeftObject`, `TextRight` / `TextRightObject`, `ButtonLeft`, `ButtonRight` |

---

## 2. Позиционирование кнопки «Моды» над `UI_SocialPanel`

Чтобы кнопка **«Моды»** не растягивала основной вертикальный список `UI_MainMenu_C.Main` и сохраняла корректное положение при любом разрешении и соотношении сторон:

1. Кнопка `UI_MenuButton_C` добавляется не в `Main`, а в корневой `CanvasPanel_0` через `UCanvasPanel::AddChildToCanvas`.
2. Из `UCanvasPanelSlot` виджета `UI_SocialPanel` считываются текущие `Anchors`, `Alignment`, `Position` и `Size`.
3. Новой кнопке задаются **те же `Anchors` и `Alignment`**, а позиция смещается вверх относительно `UI_SocialPanel` (`Position.Y = box_pos.Y - 88.0f`).
4. Стиль текста (`SelectedColorText`, `UnSelectedColorText`, `Justification`) копируется из ванильной кнопки `btn_Credits`.

---

## 3. Архитектура экрана модов (`UI_OptionsVerticalMenu_C`) и меню паузы (`UI_GameMenu_C`)

Кнопка **«Моды»** доступна как в главном меню (`UI_MainMenu_C`), так и в **меню паузы внутри игры (`UI_GameMenu_C`)**: в `UI_GameMenu_C::Main` (`VerticalBox`) добавляется кнопка `UI_MenuButton_C`, стилизованная по шаблону `btn_Settings`.

При нажатии на **«Моды»**:
1. Элементы переднего плана главного меню (`MainBorder`, `UI_NewsfeedPanel`, `UI_SocialPanel`, `btn_Mods`) или меню паузы (`MainView`) временно скрываются (`ESlateVisibility::Collapsed`).
2. Создаётся экземпляр `UI_OptionsVerticalMenu_C` через `UWidgetBlueprintLibrary::Create` и добавляется в Viewport (`AddToViewport(50)`).
3. **Левая колонка (`Main` `VerticalBox`):** очищается (`ClearChildren`) и заполняется кнопками `UI_MenuButton_C` — по одной на каждый обнаруженный мод (моды с ошибками загрузки или отсутствующими зависимостями помечаются префиксом **`[!]`**), а внизу располагаются кнопки **«По умолчанию»** (сброс настроек выбранного мода) и **«Назад»**.
4. **Правая колонка (`GameSettingsPanel` `ScrollBox`, `WidgetSwitcher` индекс `0`):** отображает настройки выбранного в левой колонке мода:
   - Для `bool`-настроек создаётся `UI_HorizontalOptionButton_Checkbox_C`.
   - Для `float`-настроек создаётся `UI_HorizontalOptionButton_Slider_C`.
   - Для `Dropdown`- и `String`-настроек используется `UI_HorizontalOptionButton_C` (`TextLeft` = подпись, `TextRight` = выбранный пункт или значение/маска `********` при `isPassword = true`, переключение по `ButtonLeft` / `ButtonRight` или редактирование строки).
   - Для модов со статусом ошибки (`MissingDependency`, `CycleDetected`, `Failed` из `ModLoadDiagnostic`) выводятся статус и текст ошибки.
   - Если у мода нет зарегистрированных настроек, выводится информационная строка (название, версия, автор).
5. Нажатие **«По умолчанию»** сбрасывает все настройки текущего мода к значениям по умолчанию и вызывает соответствующие C#-коллбэки (`IModSettingsService.ResetToDefaults`).
6. Нажатие **«Назад»** (или клавиши `ESC`) удаляет меню модов (`RemoveFromParent`) и восстанавливает видимость `UI_MainMenu_C` или `UI_GameMenu_C`.

> **Примечание:** Отладочный D3D11On12-оверлей по-прежнему доступен по клавише `F10`.

---

## 4. Регистрация настроек в C# (`IModSettingsService`)

Сервис `IModSettingsService` (пространство имён `Longhouse.Butter`) доступен через `Context.Services` и автоматически пробрасывает настройки через C ABI (`LH_ABI_VERSION = 0x00000100u`, без изменений в v0.2.0) в нативное UMG-меню.

### Методы `IModSettingsService`

```csharp
void RegisterBool(
    string modId,
    string key,
    string label,
    bool defaultValue,
    Action<bool>? onChanged = null);

void RegisterFloat(
    string modId,
    string key,
    string label,
    float defaultValue,
    float min,
    float max,
    float step,
    Action<float>? onChanged = null);

void RegisterString(
    string modId,
    string key,
    string label,
    string defaultValue,
    Action<string>? onChanged = null,
    bool isPassword = false);

void RegisterDropdown(
    string modId,
    string key,
    string label,
    IReadOnlyList<string> options,
    int defaultIndex,
    Action<int, string>? onChanged = null);

void ResetToDefaults(string modId);
```

### Пример на основе `Longhouse.SampleMod`

```csharp
using Longhouse.Butter;
using Longhouse.Core;

namespace Longhouse.SampleMod;

public sealed class SampleModConfig
{
    public bool EnableSeasonGreeting { get; set; } = true;
    public float StaminaMultiplier { get; set; } = 1.0f;
}

public sealed class SampleModEntry : ModBase
{
    private SampleModConfig _config = new();

    public override void OnLoad(IModContext context)
    {
        base.OnLoad(context);
        _config = Config.Load<SampleModConfig>();
    }

    public override void OnInitialize()
    {
        if (Context.Services.GetService(typeof(IModSettingsService)) is IModSettingsService settings)
        {
            // Checkbox (bool)
            settings.RegisterBool(
                Context.Manifest.Id,
                "EnableSeasonGreeting",
                "Приветствие при смене сезона",
                _config.EnableSeasonGreeting,
                newValue =>
                {
                    _config.EnableSeasonGreeting = newValue;
                    Config.Save(_config);
                    Logger.Info($"EnableSeasonGreeting updated to {newValue}");
                });

            // Slider (float)
            settings.RegisterFloat(
                Context.Manifest.Id,
                "StaminaMultiplier",
                "Множитель выносливости",
                _config.StaminaMultiplier,
                min: 0.5f,
                max: 3.0f,
                step: 0.1f,
                newValue =>
                {
                    _config.StaminaMultiplier = newValue;
                    Config.Save(_config);
                    Logger.Info($"StaminaMultiplier updated to {newValue:F1}");
                });
        }
    }
}
```

При изменении значения переключателя или ползунка в игре Longhouse вызывает переданный делегат `onChanged`, позволяя сразу обновить состояние мода и сохранить JSON-конфигурацию через `Config.Save(_config)`.

---

## 5. Совместимость с Medieval Dynasty 2.7.0.5 (v0.2.0)

UMG-меню модов и кнопка **«Моды»** проверены вживую на обеих поддерживаемых версиях игры — **2.1.1.2** и **2.7.0.5** — одной и той же сборкой Longhouse v0.2.0 (кнопка якорится над `UI_SocialPanel` главного меню, экран `UI_OptionsVerticalMenu_C` открывается и закрывается штатно).

Особенности версии 2.7.0.5, учтённые в нативном ядре:

- **XeSS Frame Generation и resize:** игра меняет размер back-буферов через `IDXGISwapChain3::ResizeBuffers1` (слот 39 vtable), минуя классический `ResizeBuffers` (слот 13). Longhouse перехватывает оба слота и освобождает свои D3D11On12 RT-представления перед resize, иначе DXGI возвращает `DXGI_ERROR_INVALID_CALL`.
- **Живой HUD:** тосты и всплывающие реплики в 2.7.x выводятся через живой виджет `UI_HUD_C` (`CreateMiddleNotification` / `AddNPCsConversation`), а не через `HUD_Player_C`; список доступных UMG-классов при этом пишется в `Longhouse\Logs\umg_dump.txt` как и раньше.

Подробности по совместимости обеих версий игры — в [заметках о релизе v0.2.0](../releases/v0.2.0-medieval-dynasty-2705-compatibility.md).
