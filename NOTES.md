# Starforge — технические заметки

## Архитектура

- `Engine` содержит независимую от окна и графического API модель мира и игровую логику.
- `Client` отвечает за GLFW, ввод, камеру и графический рендерер.
- `Server` использует `Engine`, но не подключает графические зависимости.

## Математика

Выбрана `System.Numerics` для внутренней модели движка:
- `Vector2`, `Vector3`, `Vector4` — векторы;
- `Quaternion` — вращение;
- `Matrix4x4` — локальные и мировые матрицы.

Матрицы преобразований используют соглашение `System.Numerics`: локальная матрица объекта умножается на мировую матрицу родителя (`Local * ParentWorld`).

## Подтверждённые API BRUTAL

Проверены по `samples/Demo/DemoVulkan.cs`, `samples/Hello/HelloVulkan.cs`,
`samples/Hello/HelloVulkanAbstractions.cs` и исходникам `Brutal.Vulkan`:

- `Glfw.Init()`, `Glfw.WindowHint(...)`, `Glfw.CreateWindow(...)`, `Glfw.PollEvents()`.
- `GlfwWindow.OnKey` с `GlfwKey`, `GlfwKeyAction`.
- `Vulkan.CreateInstance(new Instance.CreateInfo { ... })`.
- `Instance.PhysicalDevices`.
- `PhysicalDevice.GetProperties()` и `VkPhysicalDeviceProperties.DeviceType`.
- `VkPhysicalDeviceType.DiscreteGpu`.
- `PhysicalDevice.GetQueueFamilyProperties_Count()` / `GetQueueFamilyProperties_Write(...)`.
- `PhysicalDevice.GetSurfaceSupportKHR(queueFamily, surface)`.
- `PhysicalDevice.CreateDevice(...)`, `Device.GetQueue(...)`.
- `VulkanHelpers.AddPlatformRequiredExtensions(...)`.
- `VulkanHelpers.AddSwapchainExtensions(...)`.
- `VulkanHelpers.AddMandatoryIfSupportedDeviceExtensions(...)`.
- `VulkanHelpers.GetPlatformRequiredInstanceCreateFlags()`.
- `VulkanHelpers.Validation.IsSupported`.
- `Device.CreateSwapchainKHR(...)`, `Device.CreateImageView(...)`.
- `Device.CreateCommandPool(...)`, `Device.AllocateCommandBuffer(...)`.
- `CommandBuffer.Begin(...)`, `BeginRendering(...)`, `BindPipeline(...)`, `Draw(...)`, `EndRendering()`, `End()`.
- `Queue.Submit(...)`, `Queue.PresentKHR(...)`.
- `ShaderC.CreateCompiler()`, `CreateCompilerOptions()`, `Compile(...)`.
- `Device.CreateVmaAllocator(...)`, `VmaAllocator.CreateBuffer(...)`.

Примеры Vulkan-инициализации и отрисовки находятся в `BRUTAL/samples/Demo/DemoVulkan.cs`.
GLFW/Vulkan surface создаётся через `Glfw.CreateWindowSurface(...)`.

## Реализованная модель Engine

- `Scene.Transform`: позиция, Quaternion, масштаб, локальная матрица.
- `Rendering.Mesh`: CPU-геометрия с вершинами, нормалями, UV и индексами; есть генератор куба.
- `Scene.SceneObject`: имя, родитель, дети, параметры, мировая матрица.
- `Scene.CompositeObject`: контейнер составного объекта.
- `Parameters.ParameterSet`: динамические параметры Number/Text/Vector3/Boolean.
- `World.BlockWorld`: плоский массив блоков с индексом `x + SizeX * (y + SizeY * z)`.
- `World.BlockWorld.Raycast`: DDA Amanatides–Woo.
- `World.BlockSandbox`: удаление блока по лучу и установка в соседнюю ячейку.
- `Camera.FreeCamera`: математика свободной камеры и движение, ввод должен поступать из Client.

## Текущие ограничения графики

- Окно фиксированного размера 1280x720; пересоздание swapchain при resize ещё не реализовано.
- Отрисовка блоков выполняется отдельным `DrawIndexed` для каждого видимого блока; позже потребуется instancing или объединение геометрии.
- Пока используется кубическая геометрия, нет теней и сложного освещения.
- Пользователь подтвердил сборку и запуск текущей версии на своей машине.


## Стройка корабля (этапы 3-7 промта)

Основа это стройка корабля из блоков в пустом пространстве, а не мир с землёй.

Engine (без графики и окна):

- `Ships/Ship.cs`: корабль это `SceneObject` с сеткой блоков (`BlockWorld`) внутри. Лучи из мира переводятся в систему сетки через обратную мировую матрицу, поэтому корабль можно сдвигать и поворачивать. `TryPlace` ставит блок на грань, на которую смотрит луч, `TryRemove` удаляет блок (мостик удалить нельзя), `Stats` даёт число блоков, массу, центр масс и число блоков, не связанных с мостиком (обход в ширину от мостика после каждой правки).
- `Ships/BlockCatalog.cs`: типы блоков (корпус, двигатель, реактор, орудие, мостик) и их условные массы. Числа масс временные.

Client:

- `Input/InputState.cs`: клавиатура (WASD, Space вверх, LeftShift вниз, цифры 1-4 выбор блока, R осмотр) и мышь (смещение для камеры, ЛКМ удалить блок, ПКМ поставить блок). Курсор захватывается через `window.SetInputMode(GlfwInputMode.Cursor, Glfw.Constants.GLFW_CURSOR_DISABLED)`.
- `Scene/ShipBuilderScene.cs`: стартовый корабль, свободная камера, составной объект-дрон (корпус и две панели, параметры `OrbitSpeed` и `Color`), список отрисовки. Знает только Engine и System.Numerics.
- `Program.cs`: куб с индексным буфером, push constants (структура `DrawItem`, 96 байт: MVP, цвет, свет и подсветка), освещение в шейдере. Исправлены переходы раскладки цветной картинки swapchain (`Undefined -> ColorAttachmentOptimal` перед рисованием и `ColorAttachmentOptimal -> PresentSrcKHR` перед показом).

Подсветка: блок под прицелом светлеет, блок без связи с мостиком выбелен (оторвался).

Подтверждённые имена BRUTAL (сверены с исходниками и компиляцией):

- События окна: `window.OnKey(window, key, scancode, action, mods)`, `window.OnMouseButton(window, button, action, mods)` (`GlfwMouseButton.Left/Right`, `GlfwButtonAction.Press`), `window.OnCursorPos(window, double2 pos)`.
- Цифры: `GlfwKey.Number1`..`Number9`. Индекс: `VkIndexType.UInt32`.
- `CommandBuffer.PushConstants(layout, stageFlags, new ByteSize(0), value)`, `DrawIndexed(indexCount, 1, 0, 0, 0)` (indexCount типа int), `BindIndexBuffer(buffer, new ByteSize64(0), VkIndexType.UInt32)`.
- `VkPushConstantRange { StageFlags, Offset = (ByteSize32)0, Size = (ByteSize32)sizeof(T) }`.

Математика: `System.Numerics` (векторы-строки, `Model * View * Projection`). В проекции для Vulkan `M22 *= -1`. Матрицы передаются в `mat4` шейдера без транспонирования.

Ограничения: окно фиксированного размера; один вызов отрисовки на блок (позже instancing); без теней; прицел это маленький куб перед камерой; масштаб корабля должен быть равен 1.

Идеи на следующий этап: зеркальная симметрия при стройке, внутренние помещения, расчёт момента инерции для физики (Jolt), сохранение корабля в файл.


## Система Entity + Components + Prototypes (первый изолированный этап)

Модель сущностей и прототипов. Блоки уже берут свои свойства из прототипов (см. раздел «Блоки из прототипов» ниже); `Entity` пока используется для крупных объектов и тестов, а не для отдельных ячеек сетки:

- `Entities/Entity.cs`: уникальный runtime ID, `PrototypeId`, имя и набор компонентов; компоненты можно добавлять, заменять, получать и удалять во время выполнения.
- `Entities/IComponent.cs`: маркер компонента.
- `Entities/TransformComponent.cs`: компонент положения, поворота и масштаба на базе существующего `Scene.Transform`.
- `Entities/ShipBlockComponent.cs`: данные типа корабельного блока: `Mass`, `MaxHealth`, `IsCore`, `Buildable`, `Color`, `SortOrder`. Числового Id блока здесь нет, его назначает `BlockRegistry`.
- `Prototypes/PrototypeManager.cs`: загрузка `.yml`/`.yaml`, разрешение `parent`, объединение свойств одноимённых компонентов, обнаружение циклов, отсутствующих родителей и дубликатов. `LoadDirectory` проверяет весь загруженный набор и откатывает загрузку при ошибке.
- `Prototypes/ComponentFactoryRegistry.cs`: реестр фабрик компонентов. Неизвестные типы компонентов и неизвестные свойства отклоняются.
- `Prototypes/EntityFactory.cs`: создание сущности из конкретного (не abstract) прототипа.
- YAML базовой игры лежит в `Data/Prototypes`; пример отдельной модификации — в `Mods/Example/Prototypes`.

Для загрузки базовых прототипов и модификации:

```csharp
var prototypes = new PrototypeManager();
prototypes.LoadDirectory("Data/Prototypes");
prototypes.LoadDirectory("Mods/Example/Prototypes", allowOverrides: true);

var componentFactories = ComponentFactoryRegistry.CreateDefault();
var entityFactory = new EntityFactory(prototypes, componentFactories);
var hull = entityFactory.Create("example_reinforced_hull");
var block = hull.GetComponent<ShipBlockComponent>();
```

Формат компонентов на этом этапе намеренно ограничен скалярными YAML-свойствами: числа, bool и векторы в виде строки `"x,y,z"`. Для нового типа компонента нужно реализовать `IComponent` и зарегистрировать фабрику.


## Блоки из прототипов и блочные структуры

Тип блока (название, масса, здоровье, цвет, порядок в списке стройки, ядро или нет) описывается YAML-прототипом с компонентом `shipBlock` в `Data/Prototypes/Blocks`. Корабль, дрон и любой другой объект из блоков это один объект сцены `Structures/BlockStructure`; блок в его сетке хранит тип и текущее здоровье (`World/Block`: `Id`, `Health`).

Что важно знать:

- **Числовой Id блока не пишется в YAML.** `Structures/BlockRegistry` собирает все неабстрактные прототипы с компонентом `shipBlock` и назначает Id подряд (1, 2, 3...) в порядке идентификаторов прототипов. Раньше `blockId` был в YAML, и прототип-потомок (усиленный корпус из мода) наследовал номер родителя, то есть два разных блока получали один Id. Теперь так не получится. Постоянным идентификатором блока служит строка (`block_hull`), её и нужно хранить в сохранениях, а числовой Id это только номер в сетке на время работы.
- **Свойства блока.** В самой ячейке лежат только тип и здоровье (компактно). Любые дополнительные параметры можно добавить конкретному блоку позже: `structure.TryGetOrCreateBlockParameters(x, y, z, out var parameters)`. Они хранятся отдельно и только у тех блоков, которым нужны, и исчезают вместе с блоком.
- **Повреждения.** `DamageBlock(x, y, z, amount)` уменьшает здоровье; при нуле блок исчезает, срабатывает событие `BlockDestroyed`. Уничтожение блока-ядра (мостика) делает структуру разрушенной (`IsDestroyed`), в такую структуру блоки больше не ставятся. После каждой правки пересчитываются связность с мостиком, масса, центр масс и суммарное здоровье (`Stats`).
- **Не создавайте `Entity` на каждую ячейку сетки.** Для тысяч блоков это слишком тяжело: прототип описывает тип блока, а экземпляр это маленькая структура в массиве.
- Новый блок добавляется файлом `.yml` с `parent: base_ship_block` (или мод в `Mods/<Имя>/Prototypes`). В клиенте он появится в списке стройки автоматически, порядок задаёт `sortOrder`, цвет `color`. Ошибка в моде не ломает игру: мод пропускается с сообщением в консоли.
- Клиент: `Content/ContentLoader` загружает базу и моды (каталог `Data` ищется вверх от папки программы). Клавиши: цифры 1-9 выбирают блоки из списка (у вас сейчас пять, включая усиленный корпус из мода), F выстрел: 10 урона блоку под прицелом (по любому объекту), блок темнеет по мере потери здоровья.

Проверено тестом (без видеокарты): реестр из YAML вместе с модом, уникальность Id, здоровье и масса из прототипов, уничтожение блока и мостика, события, параметры блоков, работа на повёрнутой структуре, выстрелы по кораблю и дрону.


## Актуальный план галактики и секторов

Целевая модель — отдельные логические сектора галактики с большими локальными пространствами. Перемещение между ними выполняется через гиперпрыжки или физические гейты, а не при пересечении координатной границы. Полный план и очередность этапов находятся в [docs/GALAXY_AND_SECTORS.md](docs/GALAXY_AND_SECTORS.md).


## Актуальные документы проекта

- [docs/PROJECT_ROADMAP.md](docs/PROJECT_ROADMAP.md) — единая сверка фактического состояния с игровыми и техническими целями.
- [docs/GALAXY_AND_SECTORS.md](docs/GALAXY_AND_SECTORS.md) — целевая архитектура галактики и этапы перехода к отдельным секторам.
- [docs/SHARED_GAMEPLAY_ENTITIES.md](docs/SHARED_GAMEPLAY_ENTITIES.md) — актуальные multiplayer/ECS возможности и ограничения.
- [docs/ADAPTIVE_VOXEL_FRACTURE.md](docs/ADAPTIVE_VOXEL_FRACTURE.md) — текущее состояние дробления, raycast, mesh и collision helper.
