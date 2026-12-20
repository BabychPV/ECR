/**
 * Entry point of the generic tree editor (NAE plan N1/N2).
 *
 * ⚠ A folder, not a file: the model (`treeModel`, pure functions), the editor, the move dialog and the node panel - separate files
 * side by side. The editor knows nothing about the network; the connection to the contract is in `features/registries/tree`.
 */
export { TreeEditor, type TreeEditorProps, type TreeMoveRequest, type TreeNodeActions } from './TreeEditor';
export { TreeNodePanel, type TreeNodePanelProps } from './TreeNodePanel';
export {
  buildTreeIndex,
  canPlace,
  childLevelsFor,
  type TreeLevel,
  type TreeNode,
  type TreeNodeId,
} from './treeModel';
