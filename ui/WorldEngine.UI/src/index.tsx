import { ModRegistrar } from "cs2/modding";
import { WorldEnginePanel } from "mods/worldengine-panel";

const register: ModRegistrar = (moduleRegistry) => {
    moduleRegistry.append("Menu", () => <WorldEnginePanel menu />);
    moduleRegistry.append("Editor", WorldEnginePanel);
}

export default register;