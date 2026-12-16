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

## Ограничения текущей основы

Рендеринг, GPU-буферы мешей, обработка resize, реальный GLFW mouse input и визуальное выделение блока пока не реализованы. Их подключение требует отдельных этапов и проверки запуска на целевой системе.


## Первый графический этап — Vulkan triangle

- `Client/Program.cs` использует проверенный пример `BRUTAL/samples/Demo/DemoVulkan.cs` как основу: GLFW window, Vulkan instance и surface, physical device, logical device, VMA vertex buffer, swapchain, image views, GLSL -> SPIR-V через ShaderC, graphics pipeline, command buffer, синхронизация и present.
- Выбор GPU изменён: сначала проверяются устройства типа `VkPhysicalDeviceType.DiscreteGpu`, затем IntegratedGpu, VirtualGpu, Cpu и Other. Устройство принимается только если у него есть очередь, которая поддерживает Graphics и present для созданной GLFW-поверхности.
- Подтверждённые имена Vulkan API взяты непосредственно из `BRUTAL/samples/Demo/DemoVulkan.cs`; enum типов GPU проверен в `Brutal.Vulkan/Generated/Enums/VkPhysicalDeviceType.gen.cs`, поле `DeviceType` — в `VkPhysicalDeviceProperties.gen.cs`.
- Окно пока фиксированного размера 1280x720. Пересоздание swapchain при resize ещё не реализовано.
- На экране рисуется цветной треугольник на тёмном фоне. Это проверка полного графического пути, не финальный 3D-рендерер: куб, depth buffer, матрицы камеры и отрисовка мешей будут следующим графическим этапом.
- Проверка сборки в рабочей среде подготовки не выполнена: в контейнере отсутствует `dotnet`. Код перенесён из компилируемого upstream-примера BRUTAL с локальным изменением выбора GPU; сборку необходимо проверить на машине разработки.


## Песочница (этапы 3-7 промта)

Что добавлено в Client:

- `Input/InputState.cs`: клавиатура (WASD, Space вверх, LeftShift вниз, цифры 1-9 выбор блока), мышь (смещение для камеры, ЛКМ удалить блок, ПКМ поставить блок). Курсор захватывается через `window.SetInputMode(GlfwInputMode.Cursor, Glfw.Constants.GLFW_CURSOR_DISABLED)`.
- `Scene/SandboxScene.cs`: мир 32x16x32, камера, составной объект (башня из трёх частей с параметрами `SpinSpeed` и `Color`), правила редактирования, список отрисовки. Знает только Engine и System.Numerics.
- `Program.cs`: куб с индексным буфером, push constants (структура `DrawItem`, 96 байт: MVP, цвет, свет и подсветка), освещение в шейдере, отрисовка списка объектов. Исправлены переходы раскладки цветной картинки swapchain (`Undefined -> ColorAttachmentOptimal` перед рисованием и `ColorAttachmentOptimal -> PresentSrcKHR` перед показом).

Подтверждённые имена BRUTAL (сверены с исходниками и компиляцией):

- События окна: `window.OnKey(window, key, scancode, action, mods)`, `window.OnMouseButton(window, button, action, mods)` (`GlfwMouseButton.Left/Right`, `GlfwButtonAction.Press`), `window.OnCursorPos(window, double2 pos)`.
- Цифры: `GlfwKey.Number1`..`Number9`. Индекс: `VkIndexType.UInt32`.
- `CommandBuffer.PushConstants(layout, stageFlags, new ByteSize(0), value)` и `DrawIndexed(indexCount, 1, 0, 0, 0)` (indexCount типа int), `BindIndexBuffer(buffer, new ByteSize64(0), VkIndexType.UInt32)`.
- `VkPushConstantRange { StageFlags, Offset = (ByteSize32)0, Size = (ByteSize32)sizeof(T) }`.

Математика: используется `System.Numerics` (строки-векторы, `Model * View * Projection`). В проекции для Vulkan `M22 *= -1`. Матрицы передаются в `mat4` шейдера без транспонирования.

Ограничения: окно фиксированного размера; один вызов отрисовки на блок (позже заменить на instancing); без теней; прицел это маленький куб перед камерой.
