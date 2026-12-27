using System;
using System.Collections;
using System.Collections.Generic;
using System.Drawing;
using System.Reflection;
using System.Reflection.Emit;
using DXVision;
using DXVision.GUI;
using HarmonyLib;
using ZX;
using ZX.Commands;
using ZX.Components;
using ZX.Entities;
using ZX.GUI;

namespace TABCoopMod.Core
{
    /// <summary>
    /// Strongly-typed bridge to TheyAreBillions.exe and DXVision.dll internals.
    /// Isolates all obfuscated reflection/delegate lookups in one place.
    /// </summary>
    public static partial class GameBridge
    {
        public static Assembly GameAssembly { get; private set; }
        public static Assembly EngineAssembly { get; private set; }

        // Resolved Obfuscated System Types
        public static Type TypeZXGame { get; private set; }
        public static Type TypeZXSystem { get; private set; }
        public static Type TypeZXSystemGameLevel { get; private set; }
        public static Type TypeZXSystemMainMenu { get; private set; }
        public static Type TypeZXSystemCampaign { get; private set; }
        public static Type TypeZXCampaignState { get; private set; }
        public static Type TypeZXResearch { get; private set; }
        public static Type TypeZXHeroPerk { get; private set; }
        public static Type TypeZXCampaignDifficulty { get; private set; }
        public static Type TypeZXWindow { get; private set; }
        public static Type TypeZXMessageBoxHelper { get; private set; }
        public static Type TypeZXWindowMessage { get; private set; }
        public static Type TypeZXSteamManager { get; private set; }
        public static Type TypeZXSystemAudio { get; private set; }

        // Cached Reflection Handles
        private static MethodInfo _mZXGameCurrent;
        private static MethodInfo _mLevelSysCurrent;
        private static MethodInfo _mMainMenuCurrent;
        private static MethodInfo _mCampaignSysCurrent;
        private static MethodInfo _mGameStateCurrent;
        private static MethodInfo _mCampaignStateCurrent;
        private static MethodInfo _mLevelStateCurrent;
        private static MethodInfo _methodZXGameExitToCampaign;
        private static MethodInfo _methodZXGamePlayTextClip;
        private static MethodInfo _methodZXGamePlayVideo;
        private static MethodInfo _methodZXGameShowCampaignCompleted;
        private static MethodInfo _methodLevelStateAvailFood;
        private static MethodInfo _methodLevelStateAvailWorkers;
        private static MethodInfo _methodLevelStateAvailEnergy;

        private static MethodInfo _mLocalize;
        private static MethodInfo _mGetSavesDir;
        private static MethodInfo _methodWriteSaveFile;
        private static MethodInfo _methodSaveGameFlow;
        private static MethodInfo _methodLoadGameAndEnter;
        private static MethodInfo _methodShowTopBanner;
        private static MethodInfo _methodShowGroundIndicator;
        private static MethodInfo _methodLevelSysOpenGameMenu;
        private static MethodInfo _methodAssignGroupMove;
        private static MethodInfo _methodPlaceBuilding;

        private static MethodInfo _mCmdById;
        private static MethodInfo _mCmdByName;
        private static MethodInfo _mCmdExec;
        private static MethodInfo _methodCanExecuteCmd;
        private static MethodInfo _methodIsVisibleCmd;
        private static MethodInfo _methodGetResourcesCost;
        private static Type _typeCreateEntityCommand;
        public static Type TypeStructure { get; private set; }
        public static Type TypeDeffensiveStructure { get; private set; }
        public static Type TypeColonist { get; private set; }
        public static Type TypeBuilding { get; private set; }
        private static Type _typeEntityBonusCreation;
        private static Type _typeExtractFromSlot;
        private static Type _typeContractMercenary;
        private static Type _typeContractEmpireResource;
        private static Type _typeContractEmpireArmy;
        private static Type _typeContractEmpireDefense;
        private static Type _typeCustomCommandCategory;
        private static Type _typeCustomCategoryBack;
        public static Type TypeTheInn { get; private set; }
        public static Type TypeOutpost { get; private set; }
        private static Type _typeZXMissionState;
        private static MethodInfo _mMissionStateCurrent;
        private static PropertyInfo _propMissionStateEmpirePointsUsed;
        private static PropertyInfo _propCampaignStateEmpirePoints;
        public static Type TypeCUnitsHolder { get; private set; }
        private static PropertyInfo _propUnitsHolderSlots;
        private static PropertyInfo _propUnitsHolderTotalSlots;
        private static PropertyInfo _propUnitsHolderSlotsUsed;
        private static PropertyInfo _propDefCanEnterInBuildings;
        private static PropertyInfo _propSelectableEnabled;
        private static FieldInfo _fieldLevelSysMouseCell;
        private static FieldInfo _fieldLevelSysMouseWorldPos;
        private static PropertyInfo _propBonusCmdNSlot;
        private static PropertyInfo _propBonusCmdTemplate;
        private static PropertyInfo _propBonusCmdEntity;
        private static PropertyInfo _propExtractCmdNSlot;
        private static PropertyInfo _propMercCmdNSlot;
        private static PropertyInfo _propMercCmdTemplate;
        private static PropertyInfo _propMercCmdEntity;
        private static PropertyInfo _propEmpireCmdNSlot;
        private static PropertyInfo _propEmpireCmdAvailableTemplates;
        private static PropertyInfo _propEmpireCmdCustomCategory;
        private static FieldInfo _fieldCustomCategoryCurrent;
        private static MethodInfo _mTheInnGetMercenaries;
        private static PropertyInfo _propCmdableAvailableCmds;
        private static FieldInfo _fieldZXGameAllCommands;
        private static MethodInfo _methodLevelStateConsumeBonus;
        private static MethodInfo _methodLevelSysClearPendingMode;
        private static MethodInfo _methodGetTemplateFromEntityType;
        private static MethodInfo _methodEntityCanPlaceAtCell;
        private static MethodInfo _methodEntityCanPlaceAtCenter;
        private static FieldInfo _fEntityPlaceErrorMsg;
        private static FieldInfo _fieldLevelSysPendingCmd;
        private static MethodInfo _methodEntityUpdateCellPosition;

        private static MethodInfo _mGetEntityCmd;
        private static MethodInfo _mGetEntitySel;
        private static MethodInfo _mGetEntityLife;
        private static MethodInfo _mGetEntityBehaviour;
        private static MethodInfo _mGetEntityMovable;
        private static MethodInfo _mEntityRefreshBodyMask;
        private static MethodInfo _mGetEntityWatcher;
        private static Type _typeCEntityWatcher;
        private static FieldInfo _fieldWatcherTargetEntity;
        private static FieldInfo _fieldWatcherTargetId;
        private static Type _typeCBehaviour;
        private static MethodInfo _methodEntityGetDefaultParams;
        private static Type _typeUnit;

        private static FieldInfo _fieldAudioCurrent;
        private static MethodInfo _methodAudioPickWeightedVoice;
        private static MethodInfo _methodAudioPlayUniqueList;
        private static MethodInfo _methodAudioPlay2DSoundList;
        private static PropertyInfo _propDefParamsSoundsGeneric;
        private static PropertyInfo _propDefParamsSoundsAttack;
        private static PropertyInfo _propDefParamsSoundsCreation;
        private static PropertyInfo _propDefParamsSoundsSelected;

        private static Type _typeZombie;
        private static PropertyInfo _propZombieAttackCC;
        private static PropertyInfo _propMovableMode;
        private static PropertyInfo _propCBehavBehaviour;
        private static PropertyInfo _propBehavData;
        private static FieldInfo _fieldBDataTargetRef;
        private static FieldInfo _fieldBDataActionTarget;
        private static FieldInfo _fieldCmdTargetEntityRef;
        private static PropertyInfo _propTargetRefId;
        private static PropertyInfo _propBDataLastEnemy;
        private static FieldInfo _fieldMovableTargetPos;
        private static bool _zombieAggroReflectionInit;

        // 12. Random Survival Map Generator & Balance Scaling Handles
        public static Type TypeZXMapGenerator { get; private set; }
        public static Type TypeCommandCenter { get; private set; }
        public static Type TypeLocomotive { get; private set; }
        public static Type TypeRanger { get; private set; }
        public static Type TypeSoldierRegular { get; private set; }
        private static Type _typeZXRandomLevelParams;
        private static Type _typeZXMapTheme;
        private static Type _typeZXLevelExtension;
        private static Type _typeZXMapDrawer;
        private static Type _typeZXLevelEvent;
        private static MethodInfo _methodMapGeneratorGenerate;
        private static MethodInfo _methodZXMapThemeGetThemes;
        private static MethodInfo _methodLevelEventScalePop;
        private static MethodInfo _methodLevelSysCapturePanorama;
        private static MethodInfo _methodLevelSysEnterGameView;
        private static MethodInfo _mInitLevel;
        private static PropertyInfo _propLevelStateEndStatus;
        private static FieldInfo _fieldLevelSysGameEnded;
        private static FieldInfo _fieldLevelSysScreenAnim;
        private static MethodInfo _methodLevelSysTriggerGameEnd;
        private static MethodInfo _methodLevelSysShowSurvivalEnd;
        private static MethodInfo _methodLevelSysShowCampaignEnd;
        private static MethodInfo _methodGameShowMayorSelection;
        private static Type _typeZXGameState;
        private static MethodInfo _methodLevelSysRefreshSelectionGroupsHud;
        private static MethodInfo _methodLevelStateGetSelectionGroups;
        private static Type _typeKeyboardBindingsManager;
        private static MethodInfo _methodKeyboardIsKeyForCommand;
        private static FieldInfo _fieldLevelSysBuildAreaCursor;
        private static Type _typeOCellAreaCursor;
        private static FieldInfo _fieldCursorLastEnergyCell;
        private static MethodInfo _methodCursorClearEnergyPreview;
        private static MethodInfo _methodCursorUpdateVisual;
        private static Type _typeZXOrder;
        private static ConstructorInfo _ctorZXOrder;
        private static Type _typeCBuildable;
        private static PropertyInfo _propCBuildableFactor;
        private static PropertyInfo _propCBuildableMode;
        private static PropertyInfo _propStructureIsBeingBuilt;
        private static PropertyInfo _propStructureIsBeingRepaired;
        private static MethodInfo _methodBuildingRecalcResources;
        private static MethodInfo _methodStructureUpdateEnabled;
        private static MethodInfo _methodLevelStateRecordEntityCreated;
        private static MethodInfo _methodLevelSysRefreshCmdPanel;
        private static MethodInfo _methodLevelSysMarkSelectionChanged;
        private static PropertyInfo _propEntityTeam;
        private static PropertyInfo _propEntityRelation;
        private static PropertyInfo _propZxEntityBodyCollisionMask;
        private static PropertyInfo _propZxEntityLastTimeAttacked;
        private static PropertyInfo _propCLifeHasFullLife;
        private static PropertyInfo _propMovableTargetPosProp;
        private static PropertyInfo _propMovablePath;
        private static PropertyInfo _propMovableIsJumping;
        private static PropertyInfo _propMovableJumpDestiny;
        private static FieldInfo _fieldMovableMovementMode;
        private static FieldInfo _fieldMovablePendingPath;
        private static FieldInfo _fieldMovablePendingPathResult;
        private static FieldInfo _fieldMovableLastEvaluatedTarget;
        private static FieldInfo _fieldMovableDirectPathFlag;
        private static PropertyInfo _propMovableMinDist;
        private static PropertyInfo _propMovableNTries;
        private static PropertyInfo _propMovableTimeTargetPos;
        private static FieldInfo _fieldMovableStuckTs5s;
        private static FieldInfo _fieldMovableStuckTs2s;
        private static FieldInfo _fieldMovableStuckTs1s;
        private static FieldInfo _fieldMovableStuckPos5s;
        private static FieldInfo _fieldMovableStuckPos2s;
        private static FieldInfo _fieldMovableStuckPos1s;
        private static readonly List<DXEntity> _asyncSnapOverlapScratch = new List<DXEntity>(16);
        private static PropertyInfo _propRandomParamsNCells;
        private static PropertyInfo _propRandomParamsFactorDuration;
        private static PropertyInfo _propRandomParamsFactorZombiePop;
        private static PropertyInfo _propMapThemeDoomVillagesSize;
        private static PropertyInfo _propMapThemeNumTreasures;
        private static PropertyInfo _propMapThemeNumSuppyFood;
        private static PropertyInfo _propMapThemeNumSuppyEnergy;
        private static PropertyInfo _propMapThemeNumInfectedGiants;
        private static PropertyInfo _propMapThemeNumInfectedMutants;
        private static PropertyInfo _propMapThemeInfectedFactor;
        private static PropertyInfo _propMapThemeInfectedDispersion;
        private static PropertyInfo _propMapThemeMinDistWeak;
        private static PropertyInfo _propMapThemeMinDistMed;
        private static PropertyInfo _propMapThemeMinDistStrong;
        private static PropertyInfo _propMapThemeMinDistPowerful;
        private static PropertyInfo _propRandomParamsThemeType;
        private static PropertyInfo _propLevelExtMapDrawer;
        private static PropertyInfo _propLevelExtLevelEvents;
        private static PropertyInfo _propLevelExtColonistsFromTrain;
        private static PropertyInfo _propLocomotiveCarriages;
        private static PropertyInfo _propMapDrawerExtraEntities;
        private static PropertyInfo _propMapDrawerLayerTerrain;
        private static PropertyInfo _propMapDrawerLayerObjects;
        private static PropertyInfo _propMapDrawerNCells;
        private static PropertyInfo _propLevelEventStartTimeH;
        private static PropertyInfo _propLevelEventGameTimeH;
        private static PropertyInfo _propLevelEventFinalSwarm;
        private static PropertyInfo _propLevelEventAllInfectedToCC;
        private static PropertyInfo _propLevelStateExtraWorkers;
        private static PropertyInfo _propLevelStateExtraFood;
        private static MethodInfo _methodLevelStateRecalcResources;
        private static PropertyInfo _propGameStateRandom;

        private static MethodInfo _mCurCmd;
        private static MethodInfo _mSetCurrentCmd;
        private static MethodInfo _mCancelCur;
        private static MethodInfo _mCancelSlot;
        private static MethodInfo _mAdvanceCmdQueue;
        private static FieldInfo _fieldCmdTarget;
        private static FieldInfo _fieldCmdShouldUpdate;

        private static FieldInfo _fieldSelectedList;
        private static MethodInfo _mPrimarySel;
        private static MethodInfo _mUnselectAll;

        private static MethodInfo _methodShowAlert;
        private static MethodInfo _methodShowYesNo;
        private static MethodInfo _methodShowListSelector;
        private static MethodInfo _methodShowInputBox;
        private static MethodInfo _methodGetPlainTextRenderer;
        public static Type TypeDXEditBoxTypeOfInput { get; private set; }
        private static PropertyInfo _propWindowMsgTitle;
        private static PropertyInfo _propWindowMsgText;

        // 13. Phase 4 M1 Multi-Faction Mode Handles
        private static Type _typeZXSystemMapLayers;
        private static FieldInfo _fieldMapLayersCurrent;
        private static FieldInfo _fieldMapLayersEnergyGrid;
        private static FieldInfo _fieldMapLayersEnergyFrontier;
        private static FieldInfo _fieldMapLayersEnergySources;
        private static FieldInfo _fieldMapLayersEnergyLastIdx;
        private static MethodInfo _methodMapLayersRebuildEnergyGrid;
        private static MethodInfo _methodMapLayersRepaintEntities;
        internal static MethodInfo MethodMapLayersRepaintEntities => _methodMapLayersRepaintEntities;
        public static Type TypeCEnergyTransferer { get; private set; }
        public static Type TypeCNeutralJoinable { get; private set; }
        public static Type TypeCLife { get; private set; }
        public static Type TypeOEntityMeter { get; private set; }
        internal static MethodInfo MethodCLifeUpdateSceneObjParallel { get; private set; }
        internal static MethodInfo MethodCLifeIsShowAllMeters { get; private set; }
        internal static MethodInfo MethodCLifeSetShowAllMeters { get; private set; }
        internal static FieldInfo FieldCLifeEntityMeter { get; private set; }
        internal static FieldInfo FieldOEntityMeterEntity { get; private set; }
        internal static MethodInfo MethodOEntityMeterOnRender { get; private set; }
        internal static FieldInfo FieldLevelSysMouseEntity { get; private set; }
        internal static FieldInfo FieldLevelSysOWorld { get; private set; }
        internal static MethodInfo MethodLevelSysOnSceneRightClick { get; private set; }
        internal static MethodInfo MethodLevelSysGetCurrent => _mLevelSysCurrent;
        public static Type TypeTrain { get; private set; }
        public static Type TypeUpgrade { get; private set; }
        private static FieldInfo _fieldLevelStateCachedCC;
        private static MethodInfo _methodLevelStateRefreshCCCell;
        private static PropertyInfo _propLevelStateCurrentCCCell;
        private static PropertyInfo _propLevelStateInfectedDestiny;
        private static PropertyInfo _propLevelStateScriptVars;
        private static FieldInfo _fieldLevelSysCurrentCC;
        private static PropertyInfo _propBuildingInfected;
        private static PropertyInfo _propDefaultParamsEnergyRadius;
        private static Type _typeBData;
        private static MethodInfo _methodBDataGetOwner;
        private static PropertyInfo _propBDataTargetPos;
        private static PropertyInfo _propEntityRefEntity;
        private static PropertyInfo _propEntityRefId;
        private static MethodInfo _methodTerrainSystemGetCurrent;
        private static PropertyInfo _propTerrainSystemCells;

        // 14. Phase 4 M2 & M3 Multi-Faction Economy, Tech, Wonders & Visuals
        public static Type TypeTechnology { get; private set; }
        public static Type TypeCInvisibleWhenNotWatched { get; private set; }
        private static MethodInfo _methodCInvisibleUpdateOpacity;
        private static MethodInfo _methodCInvisibleOnUpdate;
        private static Action<object> _fastInvokeCInvisibleUpdateOpacity;
        private static PropertyInfo _propLevelExtHideEnemies;
        private static MethodInfo _methodLevelExtGetCurrent;
        public static Type TypeUndoBuilding { get; private set; }
        public static Type TypeDestroy { get; private set; }
        public static Type TypeInteract { get; private set; }
        public static Type TypeCResourceGenerator { get; private set; }
        public static Type TypePickableItem { get; private set; }
        public static Type TypeTheGreatTelescope { get; private set; }
        public static Type TypeTheAcademy { get; private set; }
        public static Type TypeTheSpire { get; private set; }
        public static Type TypeWoodWorkshop { get; private set; }
        public static Type TypeStoneWorkshop { get; private set; }
        public static Type TypeFoundry { get; private set; }
        public static Type TypeTheCrystalPalace { get; private set; }
        public static Type TypeTheTransmutator { get; private set; }
        public static Type TypeTheVictorious { get; private set; }
        public static Type TypeTechGreatTelescope { get; private set; }
        public static Type TypeTechSoldierAcademy { get; private set; }
        public static Type TypeTechElectricSpire { get; private set; }
        public static Type TypeZXResourcesCost { get; private set; }
        public static Type TypeZXMayor { get; private set; }

        private static FieldInfo _fLsWood, _fLsStone, _fLsIron, _fLsOil, _fLsGold, _fLsStorage;
        private static FieldInfo _fLsFoodSup, _fLsWorkSup, _fLsEngSup, _fLsFoodNeed, _fLsWorkNeed, _fLsEngNeed;
        private static FieldInfo _fLsColonists, _fLsGoldByCc, _fLsTotalStock;
        private static PropertyInfo _pLsExtraEnergy, _pLsFoodRes, _pLsWorkRes, _pLsEngRes;
        private static PropertyInfo _pLsWoodProd, _pLsStoneProd, _pLsIronProd, _pLsOilProd, _pLsGoldProd;
        private static PropertyInfo _pLsWoodProdRes, _pLsStoneProdRes, _pLsIronProdRes, _pLsOilProdRes;
        private static PropertyInfo _pLsNegGoldTurns, _pLsNegFoodTurns, _pLsNMarkets, _pLsMaxGoldExport, _pLsMaxColonists;
        private static PropertyInfo _pLsArmyGold, _pLsArmyFoodPen, _pLsStructGold, _pLsGoldPerCol;
        private static PropertyInfo _pLsBonusTemplates, _pLsOnlyOneCmds, _pLsShowFullMap, _pLsCurrentCc, _pLsMayorStates;
        private static MethodInfo _mLsRecalculate, _mLsSetEnhancerBuildings, _mLsGetEnhancerBuildings, _mLsAddWoodMarket, _mLsAddStoneMarket;
        private static MethodInfo _mLsAddIronMarket, _mLsAddOilMarket, _mLsAddGoldDirect, _mLsAddCost, _mLsConsumeCost;
        private static MethodInfo _mLsAddOnlyOne, _mLsHasOnlyOne;
        private static MethodInfo _mLsSellWood, _mLsSellStone, _mLsSellIron, _mLsSellOil;

        public static readonly object VoucherCostSwapLock = new object();
        private static MethodInfo _mResCostForType;
        private static MethodInfo _mResCostForEntity;
        private static PropertyInfo _pResGold, _pResWood, _pResStone, _pResIron, _pResOil, _pResFood, _pResWorkers, _pResEnergy;
        private static PropertyInfo _pCcTelescopeEnabled;
        private static FieldInfo _fBldgResCost, _fEntityCachedColor, _fEntityBaseColor;
        private static PropertyInfo _pBldgCanSupply, _pBldgDisabledManual, _pBldgTotalFoodSup, _pBldgTotalWorkSup, _pBldgTotalEngSup;
        private static PropertyInfo _pBldgTotalWoodSup, _pBldgTotalStoneSup, _pBldgTotalIronSup, _pBldgTotalOilSup, _pBldgTotalGoldSup, _pBldgTotalFoodNeed;
        private static PropertyInfo _pBldgEnhancerCellArea, _pBldgUnderEnhancer;
        private static FieldInfo _fBldgEnhancerCacheIter;
        private static FieldInfo _fSysColonistsList;
        private static MethodInfo _mSysColonistsRebuild;
        private static PropertyInfo _pDefMaxInstances, _pDefReturnFactor, _pDefCanEnhance, _pDefResGenTime, _pDefConvertResToGold;
        private static PropertyInfo _pDefColonists, _pDefResStorage, _pDefGoldGen, _pDefGoldPerCol, _pDefFoodNeed, _pDefWorkNeed, _pDefWorkSupply, _pDefEngNeed, _pDefEngSupply;
        private static PropertyInfo _pDefWoodGen, _pDefStoneGen, _pDefIronGen, _pDefOilGen, _pDefResCollectRadius, _pDefGoldCost, _pDefLevel;
        private static PropertyInfo _pDefMinColonists, _pDefBuildingRequisite, _pDefEntityName, _pDefPower;
        private static MethodInfo _methodCLifeApplyDamage;
        private static FieldInfo _fieldWorldGridEntitiesAtCell;
        private static FieldInfo _fieldWorldGridLocksEntitiesAtCell;
        private static MethodInfo _mCmdGetCost, _mCmdGetDefaultParams, _mCmdGetHelp;
        private static PropertyInfo _pHelpError, _pHelpResourcesCost;
        private static PropertyInfo _pCmdDefBuildingRequisite;
        private static FieldInfo _fCmdErrorMsg;
        private static PropertyInfo _pBldgOnlyOnceCmdsExecuted;
        private static PropertyInfo _pBldgDisabledNoEnergy;
        private static PropertyInfo _pDefDisableWithoutEnergy;
        public static Type TypeSystemForBuildings { get; private set; }
        public static Type TypeHumanArmyUnit { get; private set; }
        private static FieldInfo _fPickableAlreadyPicked;
        private static MethodInfo _mPickablePick;
        private static PropertyInfo _pResGenCounter;
        private static FieldInfo _fLevelSysIsLoadingSave;
        private static FieldInfo _fLevelSysArmyUnitSlots;
        private static MethodInfo _mEntityGetPortraitImage;
        private static PropertyInfo _pTrainEntity;
        public static Type TypeCInfected { get; private set; }
        private static PropertyInfo _propCInfectedZombiesRaised;
        public static Type TypeRepair { get; private set; }
        private static MethodInfo _mCCommandableBuildCmds;
        private static MethodInfo _mCCommandableClearQueue;
        private static FieldInfo _fCCommandableStaticCache;
        private static PropertyInfo _pDefCanBeDestroyed;
        private static PropertyInfo _pDefCanBeRepaired;
        private static PropertyInfo _pDefBuildingTimeFactor;
        private static PropertyInfo _pDefLife;
        internal static MethodInfo MethodDXComponentSetEntityDetachLambda { get; private set; }
        internal static MethodInfo MethodDXComponentSetEntityAttachLambda { get; private set; }
        internal static FieldInfo FieldDXComponentEntity { get; private set; }
        internal static MethodInfo MethodDXGameRemoveComponentFromList { get; private set; }
        public static Type TypeZXFileInfo { get; private set; }
        public static Type TypeZXModFile { get; private set; }
        public static Type TypeZXModFileCustomLevel { get; private set; }
        private static MethodInfo _methodZXFileInfoRead;
        private static MethodInfo _methodZXFileRead;
        private static MethodInfo _methodZXFileWrite;
        private static PropertyInfo _pMayorBonusEntities, _pMayorBonusTechs, _pMayorExtraGold, _pMayorExtraWood, _pMayorExtraStone, _pMayorExtraIron, _pMayorExtraOil;
        private static PropertyInfo _pMayorNameProp, _pMayorIdProp, _pMayorLevelProp, _pMayorQuoteProp, _pMayorActiveProp, _pMayorCustomProp, _pMayorGenderProp, _pMayorFeaturesProp, _pMayorImageProp;

        // 14. Phase 4 M4 Multi-Base Map Generator & Multi-Wave Swarms Handles
        private static PropertyInfo _propMapThemeNumDoomVillages;
        private static PropertyInfo _propMapDrawerLayerZombies;
        private static PropertyInfo _propLevelEventNTimesTriggered;
        private static PropertyInfo _propLevelEventShowCountdown;
        private static PropertyInfo _propLevelEventMaxRepetitions;
        private static PropertyInfo _propLevelEventAttackCC;
        private static PropertyInfo _propLevelEventFactorUnitsPerRep;
        private static PropertyInfo _propLevelEventMaxFactorUnitsPerRep;
        private static PropertyInfo _propLevelEventMessage;
        private static PropertyInfo _propLevelEventGenerators;
        private static PropertyInfo _propLevelEventCurrentUnitGenerators;
        private static PropertyInfo _propLevelEventCurrentIDGenerators;
        private static Type _typeCUnitGenerator;
        private static Type _typeGenerationRequest;
        private static PropertyInfo _propUnitGenConfig;
        private static PropertyInfo _propUnitGenConfigName;
        private static PropertyInfo _propGenReqIDEvent;
        private static PropertyInfo _propGenReqCount;
        private static PropertyInfo _propGenReqGenSpeed;
        private static PropertyInfo _propGenReqAttackCC;
        private static PropertyInfo _propGenReqMaxDispersion;
        private static PropertyInfo _propGenReqGenSeed;
        private static MethodInfo _methodGenReqGetTemplate;
        private static MethodInfo _methodGenReqSetTemplate;
        private static MethodInfo _methodCatalogDoomNestLarge, _methodCatalogDoomNestMedium, _methodCatalogDoomNestSmall;
        private static Type _typeCInfectionNest;
        private static PropertyInfo _propInfectionNestConfig;
        private static PropertyInfo _propInfectionNestFactor;
        private static Type _typeCMiniMapInfo;
        private static PropertyInfo _propZombieCellsAwayRoaming;
        public static Type TypeZombieGiant { get; private set; }
        public static Type TypeZombieMutant { get; private set; }
        public static Type TypeZombieStrongA { get; private set; }
        public static Type TypeZombieVenom { get; private set; }
        public static Type TypeZombieHarpy { get; private set; }
        public static Type TypeZombieDressedA { get; private set; }
        public static Type TypeZombieWeakA { get; private set; }
        public static Type TypeZombieWeakB { get; private set; }
        public static Type TypeZombieWeakC { get; private set; }
        public static Type TypeZombieMediumA { get; private set; }
        public static Type TypeZombieMediumB { get; private set; }
        public static Type TypeZombieWorkerA { get; private set; }
        public static Type TypeZombieWorkerB { get; private set; }

        // 15. Co-op Extended Tech Tree (Doc 25) Handles
        public static Type TypeSoldiersCenter { get; private set; }
        public static Type TypeAdvancedUnitCenter { get; private set; }
        public static Type TypeShockingTower { get; private set; }
        public static Type TypeEnergyWoodTower { get; private set; }
        public static Type TypeOilPlatform { get; private set; }
        public static Type TypeTechShockingTower { get; private set; }
        public static Type TypeZXCommandDefaultParams { get; private set; }
        public static Type TypeZXHelp { get; private set; }
        public static Type TypeHero { get; private set; }
        public static Type TypeZombie => _typeZombie;
        private static FieldInfo _fZXGameLanguage;
        private static MethodInfo _mCmdSetDefaultParams;
        private static MethodInfo _mCmdRefreshCostCache;
        private static MethodInfo _mLevelSysEnqueueNotif;
        private static MethodInfo _mLevelSysEnqueueNotifWithAction;
        private static PropertyInfo _pCmdId;
        private static PropertyInfo _pCmdDefOrder;
        private static PropertyInfo _pCmdDefPanelPos;
        private static PropertyInfo _pCmdDefDesc;
        private static PropertyInfo _pCmdDefAvailableFor;
        private static PropertyInfo _pCmdDefShowAsCmd;
        private static PropertyInfo _pCmdDefOnlyOne;
        private static PropertyInfo _pCmdDefBuildTimeFactor;
        private static PropertyInfo _pCmdDefGoldCost;
        private static PropertyInfo _pCmdDefWoodCost;
        private static PropertyInfo _pCmdDefStoneCost;
        private static PropertyInfo _pCmdDefIronCost;
        private static PropertyInfo _pCmdDefOilCost;
        private static PropertyInfo _pCmdDefDefaultValues;
        private static PropertyInfo _pCmdDefTimePreAction;
        private static PropertyInfo _pCmdDefTimeAction;
        private static PropertyInfo _pCmdDefTimePostAction;
        private static PropertyInfo _pCmdDefTimeLoad;
        private static PropertyInfo _pCmdDefAttackAreaType;
        private static PropertyInfo _pCmdDefEffectRadius;
        private static PropertyInfo _pHelpExtraDesc;
        private static PropertyInfo _pDefDefaultValues;
        private static PropertyInfo _pDefWalkSpeed;
        private static PropertyInfo _pDefRunSpeed;
        private static PropertyInfo _pDefVenomDamageFactor;
        private static PropertyInfo _pDefArmor;
        private static PropertyInfo _pDefDeffensesLife;
        private static PropertyInfo _pDefHeight;
        private static PropertyInfo _pDefInfectable;
        private static PropertyInfo _pDefExtraUnitsWhenInfected;
        private static PropertyInfo _pHumanExperience;
        private static PropertyInfo _pHumanIsVeteran;
        private static PropertyInfo _propDefEmpirePointsCost;
        private static Func<object, float> _fastMovableDefaultSpeedRatio;
        private static Func<DXEntity, int, bool> _fastZombieAddWaitMs;
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<object, int> _cmdAttackCycleMsCache =
            new System.Collections.Concurrent.ConcurrentDictionary<object, int>();

        /// <summary>
        /// Optional predicate set by FactionOwnershipTracker in Multi-Faction mode
        /// to restrict GetSelectedPlayerEntityIds() to entities owned by LocalPlayerId.
        /// </summary>
        public static Func<DXEntity, bool> LocalEntityControlFilter;

        public static bool IsInitialized { get; private set; }

        public static bool InitializeAndValidate()
        {
            if (IsInitialized) return true;

            try
            {
                GameAssembly = typeof(ZX.Program).Assembly;
                EngineAssembly = typeof(DXGame).Assembly;

                int missingCount = 0;
                int verifiedCount = 0;
                void Check(object member, string description)
                {
                    if (member == null)
                    {
                        missingCount++;
                        ModLogger.Error($"[GameBridge] MISSING BINDING: {description}");
                    }
                    else
                    {
                        verifiedCount++;
                        ModLogger.Verbose($"[GameBridge] Verified: {description}");
                    }
                }

                // 1. Resolve Obfuscated Core Types
                TypeZXGame = GameAssembly.GetType(ObfuscatedSymbols.Type_ZXGame);
                TypeZXSystem = GameAssembly.GetType(ObfuscatedSymbols.Type_ZXSystem);
                TypeZXSystemGameLevel = GameAssembly.GetType(ObfuscatedSymbols.Type_ZXSystemGameLevel);
                TypeZXSystemMainMenu = GameAssembly.GetType(ObfuscatedSymbols.Type_ZXSystemMainMenu);
                TypeZXSystemCampaign = GameAssembly.GetType(ObfuscatedSymbols.Type_ZXSystemCampaign);
                TypeZXCampaignState = GameAssembly.GetType("ZX.ZXCampaignState");
                TypeZXResearch = GameAssembly.GetType("ZX.ZXResearch");
                TypeZXHeroPerk = GameAssembly.GetType("ZX.ZXHeroPerk");
                TypeZXCampaignDifficulty = GameAssembly.GetType("ZX.ZXCampaignDifficulty");
                TypeZXWindow = GameAssembly.GetType("ZX.GUI.ZXWindow");
                TypeZXMessageBoxHelper = GameAssembly.GetType(ObfuscatedSymbols.Type_ZXMessageBoxHelper);
                TypeZXWindowMessage = GameAssembly.GetType("ZX.Editor.ZXWindowMessage");
                TypeZXSteamManager = GameAssembly.GetType(ObfuscatedSymbols.Type_ZXSteamManager);
                TypeDXEditBoxTypeOfInput = EngineAssembly.GetType("DXVision.DXEditBoxObject+TypeOfInput");

                Check(TypeZXGame, $"Type ZXGame ({ObfuscatedSymbols.Type_ZXGame})");
                Check(TypeZXSystemGameLevel, $"Type ZXSystemGameLevel ({ObfuscatedSymbols.Type_ZXSystemGameLevel})");
                Check(TypeZXSystemMainMenu, $"Type ZXSystemMainMenu ({ObfuscatedSymbols.Type_ZXSystemMainMenu})");
                Check(TypeZXSystemCampaign, $"Type ZXSystemCampaign ({ObfuscatedSymbols.Type_ZXSystemCampaign})");
                Check(TypeZXCampaignState, "Type ZX.ZXCampaignState");
                Check(TypeZXWindow, "Type ZX.GUI.ZXWindow");
                Check(TypeZXMessageBoxHelper, $"Type ZXMessageBoxHelper ({ObfuscatedSymbols.Type_ZXMessageBoxHelper})");
                Check(TypeZXWindowMessage, "Type ZXWindowMessage (ZX.Editor.ZXWindowMessage)");
                Check(TypeDXEditBoxTypeOfInput, "Type DXEditBoxObject.TypeOfInput");

                // 2. Singleton Getters
                _mZXGameCurrent = AccessTools.Method(TypeZXGame, ObfuscatedSymbols.Method_GetCurrentSingleton, Type.EmptyTypes);
                _mLevelSysCurrent = AccessTools.Method(TypeZXSystemGameLevel, ObfuscatedSymbols.Method_GetCurrentSingleton, Type.EmptyTypes);
                _mMainMenuCurrent = AccessTools.Method(TypeZXSystemMainMenu, ObfuscatedSymbols.Method_GetCurrentSingleton, Type.EmptyTypes);
                _mCampaignSysCurrent = TypeZXSystemCampaign != null
                    ? (AccessTools.Method(TypeZXSystemCampaign, ObfuscatedSymbols.Method_GetCurrentSingleton, Type.EmptyTypes)
                       ?? AccessTools.Property(TypeZXSystemCampaign, "Current")?.GetGetMethod(true))
                    : null;
                _mGameStateCurrent = AccessTools.Method(typeof(ZXGameState), ObfuscatedSymbols.Method_GetCurrentSingleton, Type.EmptyTypes);
                _mCampaignStateCurrent = TypeZXCampaignState != null
                    ? (AccessTools.Method(TypeZXCampaignState, ObfuscatedSymbols.Method_GetCurrentSingleton, Type.EmptyTypes)
                       ?? AccessTools.Property(TypeZXCampaignState, "Current")?.GetGetMethod(true))
                    : null;
                _mLevelStateCurrent = AccessTools.Method(typeof(ZXLevelState), ObfuscatedSymbols.Method_GetCurrentSingleton, Type.EmptyTypes);

                Check(_mZXGameCurrent, "ZXGame.Current getter");
                Check(_mLevelSysCurrent, "ZXSystemGameLevel.Current getter");
                Check(_mMainMenuCurrent, "ZXSystemMainMenu.Current getter");
                Check(_mCampaignSysCurrent, "ZXSystemCampaign.Current getter");
                Check(_mGameStateCurrent, "ZXGameState.Current getter");
                Check(_mCampaignStateCurrent, "ZXCampaignState.Current getter");
                Check(_mLevelStateCurrent, "ZXLevelState.Current getter");

                // 3. Save / Load & Localization on ZXGame
                _mLocalize = AccessTools.Method(TypeZXGame, ObfuscatedSymbols.Method_ZXGame_Localize, new[] { typeof(string) });
                _mGetSavesDir = AccessTools.Method(TypeZXGame, ObfuscatedSymbols.Method_ZXGame_GetSavesDirectory, Type.EmptyTypes);
                _methodWriteSaveFile = AccessTools.Method(TypeZXGame, ObfuscatedSymbols.Method_ZXGame_WriteSaveFile, new[] { typeof(string) });
                _methodSaveGameFlow = AccessTools.Method(TypeZXGame, ObfuscatedSymbols.Method_ZXGame_SaveGameFlow, new[] { typeof(string), typeof(Action), typeof(bool), typeof(bool) });
                _methodLoadGameAndEnter = AccessTools.Method(TypeZXGame, ObfuscatedSymbols.Method_ZXGame_LoadGameAndEnter, new[] { typeof(string) });

                Check(_mLocalize, "ZXGame.Localize");
                Check(_mGetSavesDir, "ZXGame.GetSavesDirectory");
                Check(_methodWriteSaveFile, "ZXGame.WriteSaveFile (.zxsav)");
                Check(_methodSaveGameFlow, "ZXGame.SaveGameFlow");
                Check(_methodLoadGameAndEnter, "ZXGame.LoadGameAndEnter (.zxsav)");

                // 4. Level System Methods
                _methodShowTopBanner = AccessTools.Method(TypeZXSystemGameLevel, ObfuscatedSymbols.Method_LevelSys_ShowTopBanner,
                    new[] { typeof(string), typeof(Color), typeof(int) });
                _methodShowGroundIndicator = TypeZXSystemGameLevel?.GetMethod(
                    ObfuscatedSymbols.Method_LevelSys_ShowGroundIndicator,
                    BindingFlags.Public | BindingFlags.Instance);
                _methodLevelSysOpenGameMenu = TypeZXSystemGameLevel?.GetMethod(
                    ObfuscatedSymbols.Method_LevelSys_OpenGameMenu,
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                _methodAssignGroupMove = AccessTools.Method(TypeZXSystemGameLevel, ObfuscatedSymbols.Method_LevelSys_AssignGroupMove,
                    new[] { typeof(List<DXEntity>), typeof(ZXCommand), typeof(PointF) })
                    ?? AccessTools.Method(TypeZXSystemGameLevel, ObfuscatedSymbols.Method_LevelSys_AssignGroupMove,
                        new[] { typeof(List<ZXEntity>), typeof(ZXCommand), typeof(PointF) });

                Check(_methodShowTopBanner, "ZXSystemGameLevel.ShowTopBanner");
                Check(_methodLevelSysOpenGameMenu, "ZXSystemGameLevel.OpenGameMenu");
                Check(_methodAssignGroupMove, "ZXSystemGameLevel.AssignGroupMove");

                // 5. Command Execution & Lookup
                _mCmdById = AccessTools.Method(typeof(ZXCommand), ObfuscatedSymbols.Method_ZXCommand_GetById, new[] { typeof(int) });
                _mCmdByName = AccessTools.Method(typeof(ZXCommand), ObfuscatedSymbols.Method_ZXCommand_GetByName, new[] { typeof(string) });
                _mCmdExec = AccessTools.Method(typeof(ZXCommand), ObfuscatedSymbols.Method_ZXCommand_Execute,
                    new[] { typeof(ZXEntity), typeof(ZXCommandTarget) });
                _methodCanExecuteCmd = AccessTools.Method(typeof(ZXCommand), ObfuscatedSymbols.Method_ZXCommand_CanExecute,
                    new[] { typeof(ZXEntity) });
                _methodIsVisibleCmd = AccessTools.Method(typeof(ZXCommand), ObfuscatedSymbols.Method_ZXCommand_IsVisible,
                    new[] { typeof(ZXEntity) });
                _methodGetResourcesCost = AccessTools.Method(typeof(ZXCommand), ObfuscatedSymbols.Method_ZXCommand_GetResourcesCost,
                    new[] { typeof(ZXEntity) });
                _typeCreateEntityCommand = GameAssembly.GetType("ZX.Commands.CreateEntityCommand");
                TypeStructure = GameAssembly.GetType("ZX.Entities.Structure");
                TypeColonist = GameAssembly.GetType(ObfuscatedSymbols.Type_Colonist);
                TypeBuilding = GameAssembly.GetType(ObfuscatedSymbols.Type_Building);
                _typeEntityBonusCreation = GameAssembly.GetType("ZX.Commands.EntityBonusCreation");
                _typeExtractFromSlot = GameAssembly.GetType("ZX.Commands.ExtractFromUnitHolderSlot");
                _typeContractMercenary = GameAssembly.GetType(ObfuscatedSymbols.Type_ContractMercenary);
                _typeContractEmpireResource = GameAssembly.GetType("ZX.Commands.ContractEmpireResource");
                _typeContractEmpireArmy = GameAssembly.GetType("ZX.Commands.ContractEmpireArmy");
                _typeContractEmpireDefense = GameAssembly.GetType("ZX.Commands.ContractEmpireDefense");
                _typeCustomCommandCategory = GameAssembly.GetType("ZX.Commands.CustomCommandCategory");
                _typeCustomCategoryBack = GameAssembly.GetType("ZX.Commands.CustomCategoryBack");
                TypeTheInn = GameAssembly.GetType(ObfuscatedSymbols.Type_TheInn);
                TypeOutpost = GameAssembly.GetType("ZX.Entities.Outpost");
                _typeZXMissionState = GameAssembly.GetType("ZX.ZXMissionState");
                _mMissionStateCurrent = _typeZXMissionState != null
                    ? AccessTools.Method(_typeZXMissionState, ObfuscatedSymbols.Method_GetCurrentSingleton, Type.EmptyTypes)
                    : null;
                _propMissionStateEmpirePointsUsed = _typeZXMissionState?.GetProperty("EmpirePointsUsed", BindingFlags.Public | BindingFlags.Instance);
                _propCampaignStateEmpirePoints = TypeZXCampaignState?.GetProperty("EmpirePoints", BindingFlags.Public | BindingFlags.Instance);
                _propBonusCmdNSlot = _typeEntityBonusCreation?.GetProperty("NSlot", BindingFlags.Public | BindingFlags.Instance);
                _propBonusCmdTemplate = _typeEntityBonusCreation?.GetProperty("EntityTemplate", BindingFlags.Public | BindingFlags.Instance);
                _propBonusCmdEntity = _typeEntityBonusCreation?.GetProperty("Entity", BindingFlags.Public | BindingFlags.Instance);
                _propExtractCmdNSlot = _typeExtractFromSlot?.GetProperty("NSlot", BindingFlags.Public | BindingFlags.Instance);
                _propMercCmdNSlot = _typeContractMercenary?.GetProperty("NSlot", BindingFlags.Public | BindingFlags.Instance);
                _propMercCmdTemplate = _typeContractMercenary?.GetProperty("EntityTemplate", BindingFlags.Public | BindingFlags.Instance);
                _propMercCmdEntity = _typeContractMercenary?.GetProperty("Entity", BindingFlags.Public | BindingFlags.Instance);
                _propEmpireCmdNSlot = _typeContractEmpireResource?.GetProperty("NSlot", BindingFlags.Public | BindingFlags.Instance);
                _propEmpireCmdAvailableTemplates = _typeContractEmpireResource?.GetProperty("AvailableEntityTemplates", BindingFlags.Public | BindingFlags.Instance);
                _propEmpireCmdCustomCategory = _typeContractEmpireResource?.GetProperty("CustomCategory", BindingFlags.Public | BindingFlags.Instance);
                _fieldCustomCategoryCurrent = ResolveUniqueFieldByType(
                    _typeCustomCommandCategory,
                    ObfuscatedSymbols.Field_CustomCommandCategory_Current,
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static,
                    _typeCustomCommandCategory);
                _mTheInnGetMercenaries = TypeTheInn != null
                    ? AccessTools.Method(TypeTheInn, ObfuscatedSymbols.Method_TheInn_GetMercenaries, Type.EmptyTypes)
                    : null;
                _propCmdableAvailableCmds = typeof(CCommandable).GetProperty("AvailableCommands", BindingFlags.Public | BindingFlags.Instance);
                _fieldZXGameAllCommands = TypeZXGame?.GetField(ObfuscatedSymbols.Field_ZXGame_AllCommandsList, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                _methodLevelStateConsumeBonus = AccessTools.Method(typeof(ZXLevelState), ObfuscatedSymbols.Method_ZXLevelState_ConsumeBonus, new[] { typeof(DXEntityTemplate) });
                _methodLevelSysClearPendingMode = AccessTools.Method(TypeZXSystemGameLevel, ObfuscatedSymbols.Method_LevelSys_ClearPendingBuildMode, Type.EmptyTypes);
                _methodPlaceBuilding = AccessTools.Method(typeof(Build), ObfuscatedSymbols.Method_Build_PlaceBuilding,
                    new[] { typeof(ZXEntity), typeof(ZXCommandTarget), typeof(Type), typeof(bool), typeof(bool), typeof(DXEntityTemplate) });
                _methodGetTemplateFromEntityType = AccessTools.Method(TypeZXGame, "GetTemplateFromEntityType", new[] { typeof(Type) });
                _methodEntityCanPlaceAtCell = AccessTools.Method(typeof(ZXEntity), ObfuscatedSymbols.Method_ZXEntity_CanPlaceAtCell,
                    new[] { typeof(int), typeof(int) });
                _methodEntityCanPlaceAtCenter = AccessTools.Method(typeof(ZXEntity), ObfuscatedSymbols.Method_ZXEntity_CanPlaceAtCenter,
                    new[] { typeof(int), typeof(int) });
                _fEntityPlaceErrorMsg = typeof(ZXEntity).GetField(ObfuscatedSymbols.Field_ZXEntity_PlaceErrorMsg,
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                _fieldLevelSysPendingCmd = TypeZXSystemGameLevel != null
                    ? TypeZXSystemGameLevel.GetField(ObfuscatedSymbols.Field_LevelSys_PendingCommand,
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                    : null;
                _methodEntityUpdateCellPosition = AccessTools.Method(typeof(ZXEntity), ObfuscatedSymbols.Method_ZXEntity_UpdateCellPosition,
                    Type.EmptyTypes);

                Check(_mCmdById, "ZXCommand.GetById");
                Check(_mCmdByName, "ZXCommand.GetByName");
                Check(_mCmdExec, "ZXCommand.Execute");
                Check(_methodCanExecuteCmd, "ZXCommand.CanExecute");
                Check(_methodIsVisibleCmd, "ZXCommand.IsVisible");
                Check(_methodGetResourcesCost, "ZXCommand.GetResourcesCost");
                Check(_typeCreateEntityCommand, "Type ZX.Commands.CreateEntityCommand");
                Check(TypeStructure, "Type ZX.Entities.Structure");
                Check(TypeColonist, "Type ZX.Entities.Colonist");
                Check(TypeBuilding, "Type ZX.Entities.Building");
                Check(_typeEntityBonusCreation, "Type ZX.Commands.EntityBonusCreation");
                Check(_typeExtractFromSlot, "Type ZX.Commands.ExtractFromUnitHolderSlot");
                Check(_typeContractMercenary, "Type ZX.Commands.ContractMercenary");
                Check(_typeContractEmpireResource, "Type ZX.Commands.ContractEmpireResource");
                Check(_typeContractEmpireArmy, "Type ZX.Commands.ContractEmpireArmy");
                Check(_typeContractEmpireDefense, "Type ZX.Commands.ContractEmpireDefense");
                Check(_typeCustomCommandCategory, "Type ZX.Commands.CustomCommandCategory");
                Check(_typeCustomCategoryBack, "Type ZX.Commands.CustomCategoryBack");
                Check(_propEmpireCmdNSlot, "ContractEmpireResource.NSlot");
                Check(_propEmpireCmdAvailableTemplates, "ContractEmpireResource.AvailableEntityTemplates");
                Check(_propEmpireCmdCustomCategory, "ContractEmpireResource.CustomCategory");
                Check(_fieldCustomCategoryCurrent, "CustomCommandCategory.Current");
                Check(TypeTheInn, "Type ZX.Entities.TheInn");
                Check(TypeOutpost, "Type ZX.Entities.Outpost");
                Check(_typeZXMissionState, "Type ZX.ZXMissionState");
                Check(_mMissionStateCurrent, "ZXMissionState.Current");
                Check(_propMissionStateEmpirePointsUsed, "ZXMissionState.EmpirePointsUsed");
                Check(_propCampaignStateEmpirePoints, "ZXCampaignState.EmpirePoints");
                Check(_mTheInnGetMercenaries, "TheInn.GetMercenaries");
                Check(_methodLevelStateConsumeBonus, "ZXLevelState.ConsumeBonus");
                Check(_methodPlaceBuilding, "Build.PlaceBuilding");
                Check(_methodGetTemplateFromEntityType, "ZXGame.GetTemplateFromEntityType");
                Check(_methodEntityCanPlaceAtCell, "ZXEntity.CanPlaceAtCell");
                Check(_methodEntityCanPlaceAtCenter, "ZXEntity.CanPlaceAtCenter");
                Check(_fEntityPlaceErrorMsg, "ZXEntity.PlaceErrorMsg");
                Check(_fieldLevelSysPendingCmd, "ZXSystemGameLevel.PendingCommand");
                Check(_methodEntityUpdateCellPosition, "ZXEntity.UpdateCellPosition");

                // 6. Entity & Component Helpers
                _mGetEntityCmd = AccessTools.Method(typeof(ZXEntity), ObfuscatedSymbols.Method_ZXEntity_GetCommandable, Type.EmptyTypes);
                _mGetEntitySel = AccessTools.Method(typeof(ZXEntity), ObfuscatedSymbols.Method_ZXEntity_GetSelectable, Type.EmptyTypes);
                _mGetEntityLife = AccessTools.Method(typeof(ZXEntity), ObfuscatedSymbols.Method_ZXEntity_GetLife, Type.EmptyTypes);
                _mGetEntityBehaviour = AccessTools.Method(typeof(ZXEntity), ObfuscatedSymbols.Method_ZXEntity_GetBehaviour, Type.EmptyTypes);
                _mGetEntityMovable = AccessTools.Method(typeof(ZXEntity), ObfuscatedSymbols.Method_ZXEntity_GetMovable, Type.EmptyTypes);
                _mEntityRefreshBodyMask = AccessTools.Method(typeof(ZXEntity), ObfuscatedSymbols.Method_ZXEntity_RefreshBodyMask, Type.EmptyTypes);
                _mGetEntityWatcher = AccessTools.Method(typeof(ZXEntity), ObfuscatedSymbols.Method_ZXEntity_GetWatcher, Type.EmptyTypes);
                _typeCEntityWatcher = GameAssembly.GetType(ObfuscatedSymbols.Type_CEntityWatcher);
                _fieldWatcherTargetEntity = _typeCEntityWatcher?.GetField(ObfuscatedSymbols.Field_CEntityWatcher_TargetEntity,
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                _fieldWatcherTargetId = _typeCEntityWatcher?.GetField(ObfuscatedSymbols.Field_CEntityWatcher_TargetId,
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (_fieldWatcherTargetId == null && ModLoaderCompat.IsModLoaderRuntime && _typeCEntityWatcher != null)
                {
                    foreach (var f in _typeCEntityWatcher.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                    {
                        if (f.FieldType == typeof(ulong)) { _fieldWatcherTargetId = f; break; }
                    }
                }
                _typeCBehaviour = GameAssembly.GetType(ObfuscatedSymbols.Type_CBehaviour);
                _typeZombie = GameAssembly.GetType(ObfuscatedSymbols.Type_Zombie);

                Check(_mGetEntityCmd, "ZXEntity.GetCommandable");
                Check(_mGetEntitySel, "ZXEntity.GetSelectable");
                Check(_mGetEntityLife, "ZXEntity.GetLife");
                Check(_mGetEntityBehaviour, "ZXEntity.GetBehaviour");
                Check(_mGetEntityMovable, "ZXEntity.GetMovable");
                Check(_mEntityRefreshBodyMask, "ZXEntity.RefreshBodyMask");
                Check(_mGetEntityWatcher, "ZXEntity.GetWatcher");
                Check(_typeCEntityWatcher, "Type ZX.Components.CEntityWatcher");
                Check(_fieldWatcherTargetEntity, "CEntityWatcher.TargetEntity");
                Check(_fieldWatcherTargetId, "CEntityWatcher.TargetId");
                Check(_typeCBehaviour, "Type ZX.Components.CBehaviour");
                Check(_typeZombie, "Type ZX.Entities.Zombie");

                _mCurCmd = AccessTools.Method(typeof(CCommandable), ObfuscatedSymbols.Method_CCommandable_GetCurrentCmd, Type.EmptyTypes);
                _mSetCurrentCmd = TypeCCommandable != null && TypeZXCommand != null
                    ? AccessTools.Method(TypeCCommandable, ObfuscatedSymbols.Method_CCommandable_SetCurrentCmd, new[] { TypeZXCommand })
                    : null;
                _mCancelCur = AccessTools.Method(typeof(CCommandable), ObfuscatedSymbols.Method_CCommandable_CancelCurrent, Type.EmptyTypes);
                _mCancelSlot = AccessTools.Method(typeof(CCommandable), ObfuscatedSymbols.Method_CCommandable_CancelQueueAt, new[] { typeof(int) });
                _mAdvanceCmdQueue = TypeCCommandable != null
                    ? AccessTools.Method(TypeCCommandable, ObfuscatedSymbols.Method_CCommandable_AdvanceQueue, Type.EmptyTypes)
                    : null;
                _fieldCmdTarget = TypeCCommandable?.GetField(ObfuscatedSymbols.Field_CCommandable_Target, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                _fieldCmdShouldUpdate = TypeCCommandable?.GetField(ObfuscatedSymbols.Field_CCommandable_ShouldUpdateCmd, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);

                Check(_mCurCmd, "CCommandable.GetCurrentCommand");
                Check(_mSetCurrentCmd, "CCommandable.SetCurrentCommand");
                Check(_mCancelCur, "CCommandable.CancelCurrentCommand");
                Check(_mCancelSlot, "CCommandable.CancelQueueSlot");
                Check(_mAdvanceCmdQueue, "CCommandable.AdvanceQueue");
                Check(_fieldCmdTarget, "CCommandable._Target");
                Check(_fieldCmdShouldUpdate, "CCommandable._ShouldUpdateCommand");

                // 7. Selection Helpers
                _fieldSelectedList = AccessTools.Field(typeof(CSelectable), ObfuscatedSymbols.Field_CSelectable_SelectedList);
                _mPrimarySel = AccessTools.Method(typeof(CSelectable), ObfuscatedSymbols.Method_CSelectable_GetPrimary, Type.EmptyTypes);
                _mUnselectAll = AccessTools.Method(typeof(CSelectable), ObfuscatedSymbols.Method_CSelectable_UnselectAll, Type.EmptyTypes);

                Check(_fieldSelectedList, "CSelectable.SelectedList field");
                Check(_mPrimarySel, "CSelectable.GetPrimarySelected");
                Check(_mUnselectAll, "CSelectable.UnselectAll");

                // 8. MessageBox & UI Helpers
                _methodShowAlert = AccessTools.Method(TypeZXMessageBoxHelper, ObfuscatedSymbols.Method_MsgBox_ShowAlert,
                    new[] { typeof(string), typeof(string), typeof(Action) });
                _methodShowYesNo = AccessTools.Method(TypeZXMessageBoxHelper, ObfuscatedSymbols.Method_MsgBox_ShowYesNo,
                    new[] { typeof(string), typeof(string), typeof(Action), typeof(Action) });
                _methodShowListSelector = TypeZXWindowMessage != null
                    ? AccessTools.Method(TypeZXMessageBoxHelper, ObfuscatedSymbols.Method_MsgBox_ShowListSelector,
                        new[] { TypeZXWindowMessage, typeof(Action<int>), typeof(Action), typeof(string[]) })
                    : null;
                _methodShowInputBox = TypeDXEditBoxTypeOfInput != null
                    ? AccessTools.Method(TypeZXMessageBoxHelper, ObfuscatedSymbols.Method_MsgBox_ShowInputBox,
                        new[]
                        {
                            typeof(string), typeof(string), typeof(string), TypeDXEditBoxTypeOfInput,
                            typeof(int), typeof(Action<string>), typeof(Action), typeof(Func<string, bool>)
                        })
                    : null;
                _methodGetPlainTextRenderer = AccessTools.Method(TypeZXMessageBoxHelper, ObfuscatedSymbols.Method_MsgBox_GetPlainTextRenderer, Type.EmptyTypes);
                _propWindowMsgTitle = TypeZXWindowMessage != null ? AccessTools.Property(TypeZXWindowMessage, "Title") : null;
                _propWindowMsgText = TypeZXWindowMessage != null ? AccessTools.Property(TypeZXWindowMessage, "Text") : null;

                Check(_methodShowAlert, "ZXMessageBoxHelper.ShowAlert");
                Check(_methodShowYesNo, "ZXMessageBoxHelper.ShowYesNo");
                Check(_methodShowListSelector, "ZXMessageBoxHelper.ShowListSelector");
                Check(_methodShowInputBox, "ZXMessageBoxHelper.ShowInputBox");
                Check(_methodGetPlainTextRenderer, "ZXMessageBoxHelper.GetPlainTextRenderer");
                Check(_propWindowMsgTitle, "ZXWindowMessage.Title");
                Check(_propWindowMsgText, "ZXWindowMessage.Text");

                // 9. Mayor & Modal Window Helpers
                EnsureMayorMeta();
                Check(_typeZXMayor, "Type ZX.ZXMayor");
                Check(_mayorApplyMethod, "ZXMayor.Apply");
                Check(_levelStateIsChoosingMayorMethod, "ZXLevelState.IsChoosingMayor");
                Check(_levelStateSetChoosingMayorMethod, "ZXLevelState.SetChoosingMayor");
                Check(_typeZXWindow, "Type ZX.GUI.ZXWindow");
                Check(_windowCloseMethod, "ZXWindow.Close");

                // 10. Lobby Window & MainMenu Reuse Helpers
                EnsureLobbyUiMeta();
                Check(_typeZXButtonSteam, "Type ZX.GUI.ZXButtonSteam");
                Check(_windowShowMethod, "ZXWindow.ShowWindow");
                Check(_windowAddBottomBtnMethod, "ZXWindow.AddBottomButton");
                Check(_methodReturnToMainMenu, "ZXGame.ReturnToMainMenu");
                Check(_methodMainMenuLoadSave, "ZXSystemMainMenu.LoadSave");
                Check(_methodMainMenuNewCampaign, "ZXSystemMainMenu.NewCampaign");
                Check(_methodMainMenuNewSurvival, "ZXSystemMainMenu.NewSurvival");
                Check(_methodMainMenuCustomMap, "ZXSystemMainMenu.CustomMap");
                Check(_fieldMainMenuContinueBtn, "ZXSystemMainMenu.ContinueButton");
                Check(_typeZXFontCatalogFonts, "Type ZXFontCatalog.Fonts");

                // 11. Pending Build Cost & Immediate Unit Voice Helpers
                TypeZXSystemAudio = GameAssembly.GetType(ObfuscatedSymbols.Type_ZXSystemAudio);
                _typeUnit = GameAssembly.GetType("ZX.Entities.Unit");
                _methodEntityGetDefaultParams = AccessTools.Method(typeof(ZXEntity), ObfuscatedSymbols.Method_ZXEntity_GetDefaultParams, Type.EmptyTypes);
                _fieldAudioCurrent = TypeZXSystemAudio != null ? AccessTools.Field(TypeZXSystemAudio, ObfuscatedSymbols.Field_Audio_Current) : null;
                _methodAudioPickWeightedVoice = TypeZXSystemAudio != null
                    ? AccessTools.Method(TypeZXSystemAudio, ObfuscatedSymbols.Method_Audio_PickWeightedVoice, new[] { typeof(List<string>) })
                    : null;
                _methodAudioPlayUniqueList = TypeZXSystemAudio != null
                    ? AccessTools.Method(TypeZXSystemAudio, ObfuscatedSymbols.Method_Audio_PlayUnique,
                        new[] { typeof(ZXSoundCategory), typeof(ZXUniqueSoundType), typeof(List<string>) })
                    : null;
                _methodAudioPlay2DSoundList = TypeZXSystemAudio != null
                    ? AccessTools.Method(TypeZXSystemAudio, ObfuscatedSymbols.Method_Audio_Play2DSound,
                        new[] { typeof(ZXSoundCategory), typeof(List<string>) })
                    : null;

                _methodLevelStateAvailFood = AccessTools.Method(typeof(ZXLevelState), ObfuscatedSymbols.Method_ZXLevelState_AvailFood, Type.EmptyTypes);
                _methodLevelStateAvailWorkers = AccessTools.Method(typeof(ZXLevelState), ObfuscatedSymbols.Method_ZXLevelState_AvailWorkers, Type.EmptyTypes);
                _methodLevelStateAvailEnergy = AccessTools.Method(typeof(ZXLevelState), ObfuscatedSymbols.Method_ZXLevelState_AvailEnergy, Type.EmptyTypes);

                Check(TypeZXSystemAudio, $"Type ZXSystemAudio ({ObfuscatedSymbols.Type_ZXSystemAudio})");
                Check(_typeUnit, "Type ZX.Entities.Unit");
                Check(_methodEntityGetDefaultParams, "ZXEntity.GetDefaultParams");
                Check(_fieldAudioCurrent, "ZXSystemAudio.Current");
                Check(_methodAudioPickWeightedVoice, "ZXSystemAudio.PickWeightedVoice");
                Check(_methodAudioPlayUniqueList, "ZXSystemAudio.PlayUnique(List)");
                Check(_methodAudioPlay2DSoundList, "ZXSystemAudio.Play2DSound(List)");
                Check(_methodLevelStateAvailFood, "ZXLevelState.AvailFood");
                Check(_methodLevelStateAvailWorkers, "ZXLevelState.AvailWorkers");
                Check(_methodLevelStateAvailEnergy, "ZXLevelState.AvailEnergy");

                // 12. Random Survival Map Generator & Balance Scaling Handles
                TypeZXMapGenerator = GameAssembly.GetType(ObfuscatedSymbols.Type_MapGenerator);
                TypeCommandCenter = GameAssembly.GetType(ObfuscatedSymbols.Type_CommandCenter);
                TypeLocomotive = GameAssembly.GetType("ZX.Entities.Locomotive");
                TypeRanger = GameAssembly.GetType(ObfuscatedSymbols.Type_Ranger);
                TypeSoldierRegular = GameAssembly.GetType(ObfuscatedSymbols.Type_SoldierRegular);
                _typeZXRandomLevelParams = GameAssembly.GetType(ObfuscatedSymbols.Type_ZXRandomLevelParams);
                _typeZXMapTheme = GameAssembly.GetType(ObfuscatedSymbols.Type_ZXMapTheme);
                _typeZXLevelExtension = GameAssembly.GetType(ObfuscatedSymbols.Type_ZXLevelExtension);
                _typeZXMapDrawer = GameAssembly.GetType(ObfuscatedSymbols.Type_ZXMapDrawer);
                _typeZXLevelEvent = GameAssembly.GetType(ObfuscatedSymbols.Type_ZXLevelEvent);

                _methodMapGeneratorGenerate = (TypeZXMapGenerator != null && _typeZXRandomLevelParams != null)
                    ? AccessTools.Method(TypeZXMapGenerator, ObfuscatedSymbols.Method_MapGenerator_Generate, new[] { _typeZXRandomLevelParams })
                    : null;
                _methodZXMapThemeGetThemes = _typeZXMapTheme != null
                    ? AccessTools.Method(_typeZXMapTheme, ObfuscatedSymbols.Method_ZXMapTheme_GetThemes, Type.EmptyTypes)
                    : null;
                _methodLevelEventScalePop = _typeZXLevelEvent != null
                    ? AccessTools.Method(_typeZXLevelEvent, ObfuscatedSymbols.Method_ZXLevelEvent_ScalePopulation, new[] { typeof(float), typeof(int) })
                    : null;
                _methodLevelSysCapturePanorama = TypeZXSystemGameLevel != null
                    ? AccessTools.Method(TypeZXSystemGameLevel, ObfuscatedSymbols.Method_LevelSys_CapturePanorama, new[] { typeof(string), typeof(int) })
                    : null;
                _methodLevelSysEnterGameView = TypeZXSystemGameLevel != null
                    ? AccessTools.Method(TypeZXSystemGameLevel, ObfuscatedSymbols.Method_LevelSys_EnterGameView, Type.EmptyTypes)
                    : null;
                _mInitLevel = TypeZXSystemGameLevel != null
                    ? AccessTools.Method(TypeZXSystemGameLevel, ObfuscatedSymbols.Method_LevelSys_InitLevel, new[] { typeof(DXLevel) })
                    : null;
                _propLevelStateEndStatus = AccessTools.Property(typeof(ZXLevelState), "EndStatus");
                _fieldLevelSysGameEnded = TypeZXSystemGameLevel != null
                    ? AccessTools.Field(TypeZXSystemGameLevel, ObfuscatedSymbols.Field_LevelSys_GameEndedFlag)
                    : null;
                _fieldLevelSysScreenAnim = TypeZXSystemGameLevel != null
                    ? AccessTools.Field(TypeZXSystemGameLevel, ObfuscatedSymbols.Field_LevelSys_ScreenAnim)
                    : null;
                _methodLevelSysTriggerGameEnd = TypeZXSystemGameLevel != null
                    ? AccessTools.Method(TypeZXSystemGameLevel, ObfuscatedSymbols.Method_LevelSys_TriggerGameEnd, new[] { typeof(bool) })
                    : null;
                _methodLevelSysShowSurvivalEnd = TypeZXSystemGameLevel != null
                    ? AccessTools.Method(TypeZXSystemGameLevel, ObfuscatedSymbols.Method_LevelSys_ShowSurvivalEnd, new[] { typeof(bool), typeof(bool) })
                    : null;
                _methodLevelSysShowCampaignEnd = TypeZXSystemGameLevel != null
                    ? AccessTools.Method(TypeZXSystemGameLevel, ObfuscatedSymbols.Method_LevelSys_ShowCampaignEnd, new[] { typeof(bool), typeof(bool) })
                    : null;
                _methodGameShowMayorSelection = TypeZXGame != null
                    ? AccessTools.Method(TypeZXGame, ObfuscatedSymbols.Method_ZXGame_ShowMayorSelection, Type.EmptyTypes)
                    : null;
                _typeZXGameState = typeof(ZXGameState);
                _methodLevelSysRefreshSelectionGroupsHud = TypeZXSystemGameLevel != null
                    ? AccessTools.Method(TypeZXSystemGameLevel, ObfuscatedSymbols.Method_LevelSys_RefreshSelectionGroupsHud, Type.EmptyTypes)
                    : null;
                _methodLevelStateGetSelectionGroups = AccessTools.Method(typeof(ZXLevelState), ObfuscatedSymbols.Method_ZXLevelState_GetSelectionGroups, Type.EmptyTypes);
                _typeKeyboardBindingsManager = GameAssembly.GetType(ObfuscatedSymbols.Type_KeyboardBindingsManager);
                _methodKeyboardIsKeyForCommand = _typeKeyboardBindingsManager != null
                    ? AccessTools.Method(_typeKeyboardBindingsManager, ObfuscatedSymbols.Method_Keyboard_IsKeyForCommand, new[] { typeof(DXKeys), typeof(ZXKeyboardCommand) })
                    : null;
                _fieldLevelSysBuildAreaCursor = TypeZXSystemGameLevel != null
                    ? AccessTools.Field(TypeZXSystemGameLevel, ObfuscatedSymbols.Field_LevelSys_BuildAreaCursor)
                    : null;
                _typeOCellAreaCursor = GameAssembly.GetType(ObfuscatedSymbols.Type_OCellAreaCursor);
                if (_typeOCellAreaCursor != null)
                {
                    _fieldCursorLastEnergyCell = AccessTools.Field(_typeOCellAreaCursor, ObfuscatedSymbols.Field_OCellAreaCursor_LastEnergyCell);
                    _methodCursorClearEnergyPreview = AccessTools.Method(_typeOCellAreaCursor, ObfuscatedSymbols.Method_OCellAreaCursor_ClearEnergyPreview, Type.EmptyTypes);
                    _methodCursorUpdateVisual = AccessTools.Method(_typeOCellAreaCursor, ObfuscatedSymbols.Method_OCellAreaCursor_UpdateVisual, Type.EmptyTypes);
                }
                _typeZXOrder = GameAssembly.GetType(ObfuscatedSymbols.Type_ZXOrder);
                _ctorZXOrder = (_typeZXOrder != null && TypeZXCommandTarget != null)
                    ? _typeZXOrder.GetConstructor(new[] { typeof(ZXCommand), TypeZXCommandTarget })
                    : null;
                _typeCBuildable = GameAssembly.GetType(ObfuscatedSymbols.Type_CBuildable);
                if (_typeCBuildable != null)
                {
                    _propCBuildableFactor = _typeCBuildable.GetProperty("BuildingFactor", BindingFlags.Public | BindingFlags.Instance);
                    _propCBuildableMode = _typeCBuildable.GetProperty("BuildMode", BindingFlags.Public | BindingFlags.Instance);
                }
                _propStructureIsBeingBuilt = TypeStructure?.GetProperty("IsBeingBuilt", BindingFlags.Public | BindingFlags.Instance);
                _propStructureIsBeingRepaired = TypeStructure?.GetProperty("IsBeingRepaired", BindingFlags.Public | BindingFlags.Instance);
                _methodBuildingRecalcResources = TypeBuilding != null
                    ? AccessTools.Method(TypeBuilding, ObfuscatedSymbols.Method_Building_RecalcResources, Type.EmptyTypes)
                    : null;
                _methodStructureUpdateEnabled = TypeStructure != null
                    ? AccessTools.Method(TypeStructure, ObfuscatedSymbols.Method_Structure_UpdateEnabled, Type.EmptyTypes)
                    : null;
                _methodLevelStateRecordEntityCreated = AccessTools.Method(typeof(ZXLevelState), ObfuscatedSymbols.Method_LevelState_RecordEntityCreated, new[] { typeof(DXEntity) });
                _methodLevelSysRefreshCmdPanel = TypeZXSystemGameLevel != null
                    ? AccessTools.Method(TypeZXSystemGameLevel, ObfuscatedSymbols.Method_LevelSys_RefreshCmdPanel, Type.EmptyTypes)
                    : null;
                _methodLevelSysMarkSelectionChanged = TypeZXSystemGameLevel != null
                    ? AccessTools.Method(TypeZXSystemGameLevel, ObfuscatedSymbols.Method_LevelSys_MarkSelectionChanged, Type.EmptyTypes)
                    : null;
                _propEntityTeam = TypeZXEntity?.GetProperty("Team", BindingFlags.Public | BindingFlags.Instance);
                _propEntityRelation = TypeZXEntity?.GetProperty("Relation", BindingFlags.Public | BindingFlags.Instance);
                _propZxEntityBodyCollisionMask = TypeZXEntity?.GetProperty("BodyCollisionMask", BindingFlags.Public | BindingFlags.Instance);
                _propZxEntityLastTimeAttacked = TypeZXEntity?.GetProperty("LastTimeAttacked", BindingFlags.Public | BindingFlags.Instance);
                if (TypeCMovable != null)
                {
                    _propMovableTargetPosProp = TypeCMovable.GetProperty("TargetPosition", BindingFlags.Public | BindingFlags.Instance);
                    _propMovablePath = TypeCMovable.GetProperty("Path", BindingFlags.Public | BindingFlags.Instance);
                    _propMovableIsJumping = TypeCMovable.GetProperty("IsJumping", BindingFlags.Public | BindingFlags.Instance);
                    _propMovableJumpDestiny = TypeCMovable.GetProperty("JumpDestiny", BindingFlags.Public | BindingFlags.Instance);
                    _fieldMovableMovementMode = TypeCMovable.GetField(ObfuscatedSymbols.Field_CMovable_MovementMode, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    _fieldMovablePendingPath = TypeCMovable.GetField(ObfuscatedSymbols.Field_CMovable_PendingPathRequest, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    _fieldMovablePendingPathResult = TypeCMovable.GetField(ObfuscatedSymbols.Field_CMovable_PendingPathResult, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    _fieldMovableLastEvaluatedTarget = TypeCMovable.GetField(ObfuscatedSymbols.Field_CMovable_LastEvaluatedTarget, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    _fieldMovableDirectPathFlag = TypeCMovable.GetField(ObfuscatedSymbols.Field_CMovable_DirectPathFlag, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    _fieldMovableTargetPos = TypeCMovable.GetField(ObfuscatedSymbols.Field_CMovable_TargetPosition, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    _propMovableMinDist = TypeCMovable.GetProperty("MinDistanceWithTarget", BindingFlags.Public | BindingFlags.Instance);
                    _propMovableNTries = TypeCMovable.GetProperty("NTriesToImproveMinDistanceWithTarget", BindingFlags.Public | BindingFlags.Instance);
                    _propMovableTimeTargetPos = TypeCMovable.GetProperty("TimeTargetPositionChanged", BindingFlags.Public | BindingFlags.Instance);
                    _fieldMovableStuckTs5s = TypeCMovable.GetField(ObfuscatedSymbols.Field_CMovable_StuckTimestamp5s, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    _fieldMovableStuckTs2s = TypeCMovable.GetField(ObfuscatedSymbols.Field_CMovable_StuckTimestamp2s, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    _fieldMovableStuckTs1s = TypeCMovable.GetField(ObfuscatedSymbols.Field_CMovable_StuckTimestamp1s, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    _fieldMovableStuckPos5s = TypeCMovable.GetField(ObfuscatedSymbols.Field_CMovable_StuckPos5s, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    _fieldMovableStuckPos2s = TypeCMovable.GetField(ObfuscatedSymbols.Field_CMovable_StuckPos2s, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    _fieldMovableStuckPos1s = TypeCMovable.GetField(ObfuscatedSymbols.Field_CMovable_StuckPos1s, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                }

                if (_typeZXRandomLevelParams != null)
                {
                    _propRandomParamsNCells = AccessTools.Property(_typeZXRandomLevelParams, "NCells");
                    _propRandomParamsFactorDuration = AccessTools.Property(_typeZXRandomLevelParams, "FactorGameDuration");
                    _propRandomParamsFactorZombiePop = AccessTools.Property(_typeZXRandomLevelParams, "FactorZombiePopulation");
                    _propRandomParamsThemeType = AccessTools.Property(_typeZXRandomLevelParams, "ThemeType");
                }
                if (_typeZXMapTheme != null)
                {
                    _propMapThemeNumDoomVillages = AccessTools.Property(_typeZXMapTheme, "NumDoomVillages");
                    _propMapThemeDoomVillagesSize = AccessTools.Property(_typeZXMapTheme, "DoomVillagesSize");
                    _propMapThemeNumTreasures = AccessTools.Property(_typeZXMapTheme, "NumTreasures");
                    _propMapThemeNumSuppyFood = AccessTools.Property(_typeZXMapTheme, "NumSuppyFood");
                    _propMapThemeNumSuppyEnergy = AccessTools.Property(_typeZXMapTheme, "NumSuppyEnergy");
                    _propMapThemeNumInfectedGiants = AccessTools.Property(_typeZXMapTheme, "NumInfectedGiants");
                    _propMapThemeNumInfectedMutants = AccessTools.Property(_typeZXMapTheme, "NumInfectedMutants");
                    _propMapThemeInfectedFactor = AccessTools.Property(_typeZXMapTheme, "InfectedFactor");
                    _propMapThemeInfectedDispersion = AccessTools.Property(_typeZXMapTheme, "InfectedDispersion");
                    _propMapThemeMinDistWeak = AccessTools.Property(_typeZXMapTheme, "MinDistanceForWeakInfected");
                    _propMapThemeMinDistMed = AccessTools.Property(_typeZXMapTheme, "MinDistanceForMediumInfected");
                    _propMapThemeMinDistStrong = AccessTools.Property(_typeZXMapTheme, "MinDistanceForStrongInfected");
                    _propMapThemeMinDistPowerful = AccessTools.Property(_typeZXMapTheme, "MinDistanceForPowerfulInfected");
                }
                if (_typeZXLevelExtension != null)
                {
                    _propLevelExtMapDrawer = AccessTools.Property(_typeZXLevelExtension, "MapDrawer");
                    _propLevelExtLevelEvents = AccessTools.Property(_typeZXLevelExtension, "LevelEvents");
                    _propLevelExtHideEnemies = AccessTools.Property(_typeZXLevelExtension, "HideEnemiesIfNotWatched");
                    _propLevelExtColonistsFromTrain = AccessTools.Property(_typeZXLevelExtension, "ColonistsFromTrain");
                    _methodLevelExtGetCurrent = AccessTools.Method(_typeZXLevelExtension, ObfuscatedSymbols.Method_GetCurrentSingleton, Type.EmptyTypes);
                }
                if (TypeLocomotive != null)
                {
                    _propLocomotiveCarriages = AccessTools.Property(TypeLocomotive, "Carriages");
                }
                if (_typeZXMapDrawer != null)
                {
                    _propMapDrawerExtraEntities = AccessTools.Property(_typeZXMapDrawer, "ExtraEntities");
                    _propMapDrawerLayerTerrain = AccessTools.Property(_typeZXMapDrawer, "LayerTerrain");
                    _propMapDrawerLayerObjects = AccessTools.Property(_typeZXMapDrawer, "LayerObjects");
                    _propMapDrawerLayerZombies = AccessTools.Property(_typeZXMapDrawer, "LayerZombies");
                    _propMapDrawerNCells = AccessTools.Property(_typeZXMapDrawer, "NCells");
                }
                if (_typeZXLevelEvent != null)
                {
                    _propLevelEventStartTimeH = AccessTools.Property(_typeZXLevelEvent, "StartTimeH");
                    _propLevelEventGameTimeH = AccessTools.Property(_typeZXLevelEvent, "GameTimeH");
                    _propLevelEventFinalSwarm = AccessTools.Property(_typeZXLevelEvent, "FinalSwarm");
                    _propLevelEventAllInfectedToCC = AccessTools.Property(_typeZXLevelEvent, "AllInfectedToCommandCenter");
                    _propLevelEventNTimesTriggered = AccessTools.Property(_typeZXLevelEvent, "NTimesTriggered");
                    _propLevelEventShowCountdown = AccessTools.Property(_typeZXLevelEvent, "ShowCountdown");
                    _propLevelEventMaxRepetitions = AccessTools.Property(_typeZXLevelEvent, "MaxRepetitions");
                    _propLevelEventAttackCC = AccessTools.Property(_typeZXLevelEvent, "AttackCommandCenter");
                    _propLevelEventFactorUnitsPerRep = AccessTools.Property(_typeZXLevelEvent, "FactorUnitsNumberPerRepetition");
                    _propLevelEventMaxFactorUnitsPerRep = AccessTools.Property(_typeZXLevelEvent, "MaxFactorUnitsNumberPerRepetition");
                    _propLevelEventMessage = AccessTools.Property(_typeZXLevelEvent, "Message");
                    _propLevelEventGenerators = AccessTools.Property(_typeZXLevelEvent, "Generators");
                    _propLevelEventCurrentUnitGenerators = AccessTools.Property(_typeZXLevelEvent, "CurrentUnitGenerators");
                    _propLevelEventCurrentIDGenerators = AccessTools.Property(_typeZXLevelEvent, "CurrentIDGenerators");
                }

                _typeCUnitGenerator = GameAssembly.GetType(ObfuscatedSymbols.Type_CUnitGenerator);
                if (_typeCUnitGenerator != null)
                {
                    _propUnitGenConfig = AccessTools.Property(_typeCUnitGenerator, "Configuration");
                    _propUnitGenConfigName = _propUnitGenConfig?.PropertyType?.GetProperty("Name", BindingFlags.Public | BindingFlags.Instance);
                    _typeGenerationRequest = _typeCUnitGenerator.GetNestedType("GenerationRequest", BindingFlags.Public | BindingFlags.NonPublic);
                    if (_typeGenerationRequest != null)
                    {
                        _propGenReqIDEvent = AccessTools.Property(_typeGenerationRequest, "IDEvent");
                        _propGenReqCount = AccessTools.Property(_typeGenerationRequest, "Count");
                        _propGenReqGenSpeed = AccessTools.Property(_typeGenerationRequest, "GenerationSpeed");
                        _propGenReqAttackCC = AccessTools.Property(_typeGenerationRequest, "AttackCommandCenter");
                        _propGenReqMaxDispersion = AccessTools.Property(_typeGenerationRequest, "MaxCellDispersionGeneration");
                        _propGenReqGenSeed = AccessTools.Property(_typeGenerationRequest, "GenerationSeed");
                        _methodGenReqGetTemplate = AccessTools.Method(_typeGenerationRequest, ObfuscatedSymbols.Method_GenerationRequest_GetTemplate, Type.EmptyTypes);
                        _methodGenReqSetTemplate = AccessTools.Method(_typeGenerationRequest, ObfuscatedSymbols.Method_GenerationRequest_SetTemplate);
                    }
                }
                _typeCInfectionNest = GameAssembly.GetType(ObfuscatedSymbols.Type_CInfectionNest);
                if (_typeCInfectionNest != null)
                {
                    _propInfectionNestConfig = AccessTools.Property(_typeCInfectionNest, "Configuration");
                    _propInfectionNestFactor = _propInfectionNestConfig?.PropertyType?.GetProperty("InfectedFactor", BindingFlags.Public | BindingFlags.Instance);
                }
                _typeCMiniMapInfo = GameAssembly.GetType(ObfuscatedSymbols.Type_CMiniMapInfo);
                if (_typeZombie != null)
                {
                    _propZombieCellsAwayRoaming = AccessTools.Property(_typeZombie, "CellsAwayCommandCenterWhenRoaming");
                }
                TypeZombieGiant = GameAssembly.GetType(ObfuscatedSymbols.Type_ZombieGiant);
                TypeZombieMutant = GameAssembly.GetType(ObfuscatedSymbols.Type_ZombieMutant);
                TypeZombieStrongA = GameAssembly.GetType(ObfuscatedSymbols.Type_ZombieStrongA);
                TypeZombieVenom = GameAssembly.GetType(ObfuscatedSymbols.Type_ZombieVenom);
                TypeZombieHarpy = GameAssembly.GetType(ObfuscatedSymbols.Type_ZombieHarpy);
                TypeZombieDressedA = GameAssembly.GetType(ObfuscatedSymbols.Type_ZombieDressedA);
                TypeZombieWeakA = GameAssembly.GetType(ObfuscatedSymbols.Type_ZombieWeakA);
                TypeZombieWeakB = GameAssembly.GetType(ObfuscatedSymbols.Type_ZombieWeakB);
                TypeZombieWeakC = GameAssembly.GetType(ObfuscatedSymbols.Type_ZombieWeakC);
                TypeZombieMediumA = GameAssembly.GetType(ObfuscatedSymbols.Type_ZombieMediumA);
                TypeZombieMediumB = GameAssembly.GetType(ObfuscatedSymbols.Type_ZombieMediumB);
                TypeZombieWorkerA = GameAssembly.GetType(ObfuscatedSymbols.Type_ZombieWorkerA);
                TypeZombieWorkerB = GameAssembly.GetType(ObfuscatedSymbols.Type_ZombieWorkerB);
                var catalogBuildingsType = GameAssembly.GetType($"{ObfuscatedSymbols.Type_EntityTemplateCatalog}+{ObfuscatedSymbols.NestedType_Catalog_Buildings}");
                if (catalogBuildingsType != null)
                {
                    _methodCatalogDoomNestLarge = AccessTools.Method(catalogBuildingsType, ObfuscatedSymbols.Method_Catalog_DoomNestLarge, Type.EmptyTypes);
                    _methodCatalogDoomNestMedium = AccessTools.Method(catalogBuildingsType, ObfuscatedSymbols.Method_Catalog_DoomNestMedium, Type.EmptyTypes);
                    _methodCatalogDoomNestSmall = AccessTools.Method(catalogBuildingsType, ObfuscatedSymbols.Method_Catalog_DoomNestSmall, Type.EmptyTypes);
                }
                var lsType = LevelStateType ?? GameAssembly.GetType("ZX.ZXLevelState");
                if (lsType != null)
                {
                    _propLevelStateExtraWorkers = AccessTools.Property(lsType, "CommandCenterExtraWorkers");
                    _propLevelStateExtraFood = AccessTools.Property(lsType, "CommandCenterExtraFood");
                    _methodLevelStateRecalcResources = AccessTools.Method(lsType, ObfuscatedSymbols.Method_ZXLevelState_RecalcResources, Type.EmptyTypes);
                    _fieldLevelStateCachedCC = AccessTools.Field(lsType, ObfuscatedSymbols.Field_ZXLevelState_CachedCC);
                    _methodLevelStateRefreshCCCell = AccessTools.Method(lsType, ObfuscatedSymbols.Method_ZXLevelState_RefreshCCCell, Type.EmptyTypes);
                    _propLevelStateCurrentCCCell = AccessTools.Property(lsType, "CurrentCommandCenterCell");
                    _propLevelStateInfectedDestiny = AccessTools.Property(lsType, "DefaultCellInfectedDestiny");
                    _propLevelStateScriptVars = AccessTools.Property(lsType, "ScriptVariables");
                }
                _propGameStateRandom = _typeZXGameState?.GetProperty("Random", BindingFlags.Public | BindingFlags.Instance);

                _typeZXSystemMapLayers = GameAssembly.GetType(ObfuscatedSymbols.Type_ZXSystemMapLayers);
                if (_typeZXSystemMapLayers != null)
                {
                    _fieldMapLayersCurrent = AccessTools.Field(_typeZXSystemMapLayers, ObfuscatedSymbols.Field_MapLayers_Current);
                    _fieldMapLayersEnergyGrid = AccessTools.Field(_typeZXSystemMapLayers, ObfuscatedSymbols.Field_MapLayers_EnergyGrid);
                    _fieldMapLayersEnergyFrontier = AccessTools.Field(_typeZXSystemMapLayers, ObfuscatedSymbols.Field_MapLayers_EnergyFrontier);
                    _fieldMapLayersEnergySources = AccessTools.Field(_typeZXSystemMapLayers, ObfuscatedSymbols.Field_MapLayers_EnergySources);
                    _fieldMapLayersEnergyLastIdx = AccessTools.Field(_typeZXSystemMapLayers, ObfuscatedSymbols.Field_MapLayers_EnergyLastIdx);
                    _fieldMapLayersEnergyInitDone = AccessTools.Field(_typeZXSystemMapLayers, ObfuscatedSymbols.Field_MapLayers_EnergyInitDone);
                    _fieldMapLayersEnergyLock = AccessTools.Field(_typeZXSystemMapLayers, ObfuscatedSymbols.Field_MapLayers_EnergyLock);
                    _propMapLayersNEnergyChanges = AccessTools.Property(_typeZXSystemMapLayers, "NEnergyMapChanges");
                    _propMapLayersLayerEnergyUpdated = AccessTools.Property(_typeZXSystemMapLayers, "LayerEnergyUpdated");
                    _methodMapLayersRebuildEnergyGrid = AccessTools.Method(_typeZXSystemMapLayers, ObfuscatedSymbols.Method_MapLayers_RebuildEnergyGrid, Type.EmptyTypes);
                    _methodMapLayersHasPathToAnyCC = AccessTools.Method(_typeZXSystemMapLayers, ObfuscatedSymbols.Method_MapLayers_HasPathToAnyCC, new[] { typeof(Point) });
                    _methodMapLayersHasPathBetween = AccessTools.Method(_typeZXSystemMapLayers, ObfuscatedSymbols.Method_MapLayers_HasPathBetween, new[] { typeof(Point), typeof(Point) });
                    _methodMapLayersRepaintEntities = FindMapLayersRepaintEntitiesMethod(_typeZXSystemMapLayers);
                }
                TypeCEnergyTransferer = GameAssembly.GetType(ObfuscatedSymbols.Type_CEnergyTransferer);
                _methodEnergyTransfererUpdateGrid = TypeCEnergyTransferer != null
                    ? AccessTools.Method(TypeCEnergyTransferer, ObfuscatedSymbols.Method_CEnergyTransferer_UpdateGrid, Type.EmptyTypes)
                    : null;
                _fieldEnergyTransfererLastCell = TypeCEnergyTransferer != null
                    ? AccessTools.Field(TypeCEnergyTransferer, ObfuscatedSymbols.Field_CEnergyTransferer_LastCell)
                    : null;
                _fieldEnergyTransfererIsActive = TypeCEnergyTransferer != null
                    ? AccessTools.Field(TypeCEnergyTransferer, ObfuscatedSymbols.Field_CEnergyTransferer_IsActive)
                    : null;
                _fieldBuildingHasEnergyConn = TypeBuilding != null
                    ? AccessTools.Field(TypeBuilding, ObfuscatedSymbols.Field_Building_HasEnergyConnection)
                    : null;
                _methodBuildingRefreshEnergy = TypeBuilding != null
                    ? AccessTools.Method(TypeBuilding, ObfuscatedSymbols.Method_Building_RefreshEnergy, new[] { typeof(bool) })
                    : null;
                _methodLevelSysIsCellPlayableForEnergy = TypeZXSystemGameLevel != null
                    ? AccessTools.Method(TypeZXSystemGameLevel, ObfuscatedSymbols.Method_LevelSys_IsCellPlayableForEnergy, new[] { typeof(int), typeof(int) })
                    : null;
                TypeCNeutralJoinable = GameAssembly.GetType(ObfuscatedSymbols.Type_CNeutralJoinable);
                TypeCLife = GameAssembly.GetType(ObfuscatedSymbols.Type_CLife);
                _propCLifeHasFullLife = TypeCLife?.GetProperty("HasFullLife", BindingFlags.Public | BindingFlags.Instance);
                TypeOEntityMeter = GameAssembly.GetType(ObfuscatedSymbols.Type_OEntityMeter);
                MethodCLifeUpdateSceneObjParallel = TypeCLife != null
                    ? AccessTools.Method(TypeCLife, ObfuscatedSymbols.Method_CLife_UpdateSceneObjectParallel, Type.EmptyTypes)
                    : null;
                MethodCLifeIsShowAllMeters = TypeCLife != null
                    ? AccessTools.Method(TypeCLife, ObfuscatedSymbols.Method_CLife_IsShowAllMeters, Type.EmptyTypes)
                    : null;
                MethodCLifeSetShowAllMeters = TypeCLife != null
                    ? AccessTools.Method(TypeCLife, ObfuscatedSymbols.Method_CLife_SetShowAllMeters, new[] { typeof(bool) })
                    : null;
                FieldCLifeEntityMeter = TypeCLife?.GetField(ObfuscatedSymbols.Field_CLife_EntityMeter, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                FieldOEntityMeterEntity = TypeOEntityMeter?.GetField(ObfuscatedSymbols.Field_OEntityMeter_Entity, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                MethodOEntityMeterOnRender = TypeOEntityMeter != null
                    ? AccessTools.Method(TypeOEntityMeter, "OnRender", Type.EmptyTypes)
                    : null;
                FieldLevelSysMouseEntity = TypeZXSystemGameLevel?.GetField(ObfuscatedSymbols.Field_LevelSys_MouseEntity, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                FieldLevelSysOWorld = TypeZXSystemGameLevel?.GetField(ObfuscatedSymbols.Field_LevelSys_OWorld, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (FieldLevelSysOWorld == null && TypeZXSystemGameLevel != null)
                {
                    var lvlFields = TypeZXSystemGameLevel.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    for (int i = 0; i < lvlFields.Length; i++)
                    {
                        if (typeof(DXIsometricGridObject).IsAssignableFrom(lvlFields[i].FieldType))
                        {
                            FieldLevelSysOWorld = lvlFields[i];
                            break;
                        }
                    }
                }
                MethodLevelSysOnSceneRightClick = TypeZXSystemGameLevel != null
                    ? AccessTools.Method(TypeZXSystemGameLevel, ObfuscatedSymbols.Method_LevelSys_OnSceneRightClick)
                    : null;
                var damageEnumType = GameAssembly.GetType(ObfuscatedSymbols.Type_ZXDamageType);
                _methodCLifeApplyDamage = (TypeCLife != null && damageEnumType != null)
                    ? AccessTools.Method(TypeCLife, ObfuscatedSymbols.Method_CLife_ApplyDamage, new[] { typeof(int), typeof(bool), damageEnumType })
                    : null;
                _fieldWorldGridEntitiesAtCell = AccessTools.Field(typeof(DXWorldGrid), "_EntitiesAtCell");
                _fieldWorldGridLocksEntitiesAtCell = AccessTools.Field(typeof(DXWorldGrid), "_LocksEntitiesAtCell");
                TypeDeffensiveStructure = GameAssembly.GetType("ZX.Entities.DeffensiveStructure");
                TypeTrain = GameAssembly.GetType(ObfuscatedSymbols.Type_Train);
                TypeUpgrade = GameAssembly.GetType(ObfuscatedSymbols.Type_Upgrade);
                TypeCInvisibleWhenNotWatched = GameAssembly.GetType(ObfuscatedSymbols.Type_CInvisibleWhenNotWatched);
                _methodCInvisibleUpdateOpacity = TypeCInvisibleWhenNotWatched != null
                    ? AccessTools.Method(TypeCInvisibleWhenNotWatched, ObfuscatedSymbols.Method_CInvisibleWhenNotWatched_UpdateOpacity, Type.EmptyTypes)
                    : null;
                _methodCInvisibleOnUpdate = TypeCInvisibleWhenNotWatched != null
                    ? AccessTools.Method(TypeCInvisibleWhenNotWatched, ObfuscatedSymbols.Method_CInvisibleWhenNotWatched_OnUpdate, Type.EmptyTypes)
                    : null;
                if (TypeCInvisibleWhenNotWatched != null && _methodCInvisibleUpdateOpacity != null)
                {
                    try
                    {
                        var dmUpd = new System.Reflection.Emit.DynamicMethod(
                            "TABCoop_CInvisible_UpdateOpacity",
                            typeof(void),
                            new[] { typeof(object) },
                            typeof(GameBridge).Module,
                            skipVisibility: true);
                        var il = dmUpd.GetILGenerator();
                        il.Emit(System.Reflection.Emit.OpCodes.Ldarg_0);
                        il.Emit(System.Reflection.Emit.OpCodes.Castclass, TypeCInvisibleWhenNotWatched);
                        il.Emit(System.Reflection.Emit.OpCodes.Callvirt, _methodCInvisibleUpdateOpacity);
                        il.Emit(System.Reflection.Emit.OpCodes.Ret);
                        _fastInvokeCInvisibleUpdateOpacity = (Action<object>)dmUpd.CreateDelegate(typeof(Action<object>));
                    }
                    catch { }
                }
                _fieldLevelSysCurrentCC = TypeZXSystemGameLevel != null
                    ? AccessTools.Field(TypeZXSystemGameLevel, ObfuscatedSymbols.Field_LevelSys_CurrentCC)
                    : null;
                _propBuildingInfected = TypeBuilding?.GetProperty("Infected", BindingFlags.Public | BindingFlags.Instance);
                if (TypeZXEntity != null)
                {
                    var defParamsType = _methodEntityGetDefaultParams?.ReturnType;
                    _propDefaultParamsEnergyRadius = defParamsType?.GetProperty("EnergyTransferRadius", BindingFlags.Public | BindingFlags.Instance);
                }
                _typeBData = GameAssembly.GetType("ZX.Behaviours.BData");
                if (_typeBData != null)
                {
                    _methodBDataGetOwner = AccessTools.Method(_typeBData, ObfuscatedSymbols.Method_BData_GetOwner, Type.EmptyTypes);
                    _propBDataTargetPos = _typeBData.GetProperty("TargetPosition", BindingFlags.Public | BindingFlags.Instance);
                    _fieldBDataTargetRef = _typeBData.GetField(ObfuscatedSymbols.Field_BData_TargetRef, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    _fieldBDataActionTarget = _typeBData.GetField(ObfuscatedSymbols.Field_BData_ActionTarget, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    if (_fieldBDataActionTarget == null && ModLoaderCompat.IsModLoaderRuntime && TypeZXCommandTarget != null)
                    {
                        foreach (var f in _typeBData.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                        {
                            if (f.FieldType == TypeZXCommandTarget) { _fieldBDataActionTarget = f; break; }
                        }
                    }
                    _propBDataLastEnemy = _typeBData.GetProperty("LastEnemyPosition", BindingFlags.Public | BindingFlags.Instance);
                }
                if (TypeZXCommandTarget != null)
                {
                    _fieldCmdTargetEntityRef = TypeZXCommandTarget.GetField(ObfuscatedSymbols.Field_ZXCommandTarget_EntityRef, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    if (_fieldCmdTargetEntityRef == null && ModLoaderCompat.IsModLoaderRuntime)
                    {
                        foreach (var f in TypeZXCommandTarget.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                        {
                            if (f.FieldType.IsGenericType && f.FieldType.Name.StartsWith("DXEntityRef", StringComparison.Ordinal))
                            {
                                _fieldCmdTargetEntityRef = f;
                                break;
                            }
                        }
                    }
                }

                // 14. Phase 4 M2 & M3 bindings
                TypeTechnology = GameAssembly.GetType(ObfuscatedSymbols.Type_Technology);
                TypeUndoBuilding = GameAssembly.GetType(ObfuscatedSymbols.Type_UndoBuilding);
                TypeDestroy = GameAssembly.GetType(ObfuscatedSymbols.Type_Destroy);
                TypeInteract = GameAssembly.GetType(ObfuscatedSymbols.Type_Interact);
                TypeCResourceGenerator = GameAssembly.GetType(ObfuscatedSymbols.Type_CResourceGenerator);
                TypePickableItem = GameAssembly.GetType(ObfuscatedSymbols.Type_PickableItem);
                TypeTheGreatTelescope = GameAssembly.GetType("ZX.Entities.TheGreatTelescope");
                TypeTheAcademy = GameAssembly.GetType("ZX.Entities.TheAcademy");
                TypeTheSpire = GameAssembly.GetType("ZX.Entities.TheSpire");
                TypeWoodWorkshop = GameAssembly.GetType("ZX.Entities.WoodWorkshop");
                TypeStoneWorkshop = GameAssembly.GetType("ZX.Entities.StoneWorkshop");
                TypeFoundry = GameAssembly.GetType("ZX.Entities.Foundry");
                TypeTheCrystalPalace = GameAssembly.GetType("ZX.Entities.TheCrystalPalace");
                TypeTheTransmutator = GameAssembly.GetType("ZX.Entities.TheTransmutator");
                TypeTheVictorious = GameAssembly.GetType("ZX.Entities.TheVictorious");
                TypeTechGreatTelescope = GameAssembly.GetType("ZX.Commands.TechTheGreatTelescope");
                TypeTechSoldierAcademy = GameAssembly.GetType("ZX.Commands.TechTheSoldierAcademy");
                TypeTechElectricSpire = GameAssembly.GetType("ZX.Commands.TechTheElectricSpire");
                TypeZXResourcesCost = GameAssembly.GetType("ZX.ZXResourcesCost");
                TypeZXMayor = GameAssembly.GetType("ZX.ZXMayor");

                if (lsType != null)
                {
                    BindingFlags bfInst = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                    _fLsWood = lsType.GetField(ObfuscatedSymbols.Field_LevelState_Wood, bfInst);
                    _fLsStone = lsType.GetField(ObfuscatedSymbols.Field_LevelState_Stone, bfInst);
                    _fLsIron = lsType.GetField(ObfuscatedSymbols.Field_LevelState_Iron, bfInst);
                    _fLsOil = lsType.GetField(ObfuscatedSymbols.Field_LevelState_Oil, bfInst);
                    _fLsGold = lsType.GetField(ObfuscatedSymbols.Field_LevelState_Gold, bfInst);
                    _fLsStorage = lsType.GetField(ObfuscatedSymbols.Field_LevelState_ResourceStorage, bfInst);
                    _fLsFoodSup = lsType.GetField(ObfuscatedSymbols.Field_LevelState_FoodSupply, bfInst);
                    _fLsWorkSup = lsType.GetField(ObfuscatedSymbols.Field_LevelState_WorkersSupply, bfInst);
                    _fLsEngSup = lsType.GetField(ObfuscatedSymbols.Field_LevelState_EnergySupply, bfInst);
                    _fLsFoodNeed = lsType.GetField(ObfuscatedSymbols.Field_LevelState_FoodNeeded, bfInst);
                    _fLsWorkNeed = lsType.GetField(ObfuscatedSymbols.Field_LevelState_WorkersNeeded, bfInst);
                    _fLsEngNeed = lsType.GetField(ObfuscatedSymbols.Field_LevelState_EnergyNeeded, bfInst);
                    _fLsColonists = lsType.GetField(ObfuscatedSymbols.Field_LevelState_Colonists, bfInst);
                    _fLsGoldByCc = lsType.GetField(ObfuscatedSymbols.Field_LevelState_GoldByCC, bfInst);
                    _fLsTotalStock = lsType.GetField(ObfuscatedSymbols.Field_LevelState_TotalStock, bfInst);

                    _pLsExtraEnergy = lsType.GetProperty("CommandCenterExtraEnergy", bfInst);
                    _pLsFoodRes = lsType.GetProperty("FoodReserved", bfInst);
                    _pLsWorkRes = lsType.GetProperty("WorkersReserved", bfInst);
                    _pLsEngRes = lsType.GetProperty("EnergyReserved", bfInst);
                    _pLsWoodProd = lsType.GetProperty("WoodProduction", bfInst);
                    _pLsStoneProd = lsType.GetProperty("StoneProduction", bfInst);
                    _pLsIronProd = lsType.GetProperty("IronProduction", bfInst);
                    _pLsOilProd = lsType.GetProperty("OilProduction", bfInst);
                    _pLsGoldProd = lsType.GetProperty("GoldProduction", bfInst);
                    _pLsWoodProdRes = lsType.GetProperty("WoodProductionReserved", bfInst);
                    _pLsStoneProdRes = lsType.GetProperty("StoneProductionReserved", bfInst);
                    _pLsIronProdRes = lsType.GetProperty("IronProductionReserved", bfInst);
                    _pLsOilProdRes = lsType.GetProperty("OilProductionReserved", bfInst);
                    _pLsNegGoldTurns = lsType.GetProperty("NTurnsWithNegativeGold", bfInst);
                    _pLsNegFoodTurns = lsType.GetProperty("NTurnsWithNegativeFood", bfInst);
                    _pLsNMarkets = lsType.GetProperty("NMarkets", bfInst);
                    _pLsMaxGoldExport = lsType.GetProperty("MaxGoldByExportingExcedents", bfInst);
                    _pLsMaxColonists = lsType.GetProperty("MaxColonists", bfInst);
                    _pLsArmyGold = lsType.GetProperty("ArmyGoldCost", bfInst);
                    _pLsArmyFoodPen = lsType.GetProperty("ArmyFoodPenaltyCost", bfInst);
                    _pLsStructGold = lsType.GetProperty("StructuresGoldCost", bfInst);
                    _pLsGoldPerCol = lsType.GetProperty("TotalGoldPerColonists", bfInst);
                    _pLsBonusTemplates = lsType.GetProperty("BonusEntityTemplates", bfInst);
                    _pLsMayorStates = lsType.GetProperty("MayorStates", bfInst);
                    _pLsOnlyOneCmds = lsType.GetProperty("OnlyOneExecutedCommandsFinished", bfInst);
                    _pLsShowFullMap = lsType.GetProperty("ShowFullMap", bfInst);
                    _pLsCurrentCc = lsType.GetProperty("CurrentCommandCenter", bfInst);

                    _mLsRecalculate = AccessTools.Method(lsType, ObfuscatedSymbols.Method_LevelState_Recalculate, Type.EmptyTypes);
                    _mLsSetEnhancerBuildings = AccessTools.Method(lsType, ObfuscatedSymbols.Method_LevelState_SetEnhancerBuildings);
                    _mLsGetEnhancerBuildings = AccessTools.Method(lsType, ObfuscatedSymbols.Method_LevelState_GetEnhancerBuildings, Type.EmptyTypes);
                    _mLsAddWoodMarket = AccessTools.Method(lsType, ObfuscatedSymbols.Method_LevelState_AddWoodWithMarket, new[] { typeof(int) });
                    _mLsAddStoneMarket = AccessTools.Method(lsType, ObfuscatedSymbols.Method_LevelState_AddStoneWithMarket, new[] { typeof(int) });
                    _mLsAddIronMarket = AccessTools.Method(lsType, ObfuscatedSymbols.Method_LevelState_AddIronWithMarket, new[] { typeof(int) });
                    _mLsAddOilMarket = AccessTools.Method(lsType, ObfuscatedSymbols.Method_LevelState_AddOilWithMarket, new[] { typeof(int) });
                    _mLsAddGoldDirect = AccessTools.Method(lsType, ObfuscatedSymbols.Method_LevelState_AddGoldDirect, new[] { typeof(int) });
                    if (TypeZXResourcesCost != null)
                    {
                        _mLsAddCost = AccessTools.Method(lsType, ObfuscatedSymbols.Method_LevelState_AddCost, new[] { TypeZXResourcesCost });
                        _mLsConsumeCost = AccessTools.Method(lsType, ObfuscatedSymbols.Method_LevelState_ConsumeCost, new[] { TypeZXResourcesCost });
                    }
                    if (TypeZXCommand != null)
                    {
                        _mLsAddOnlyOne = AccessTools.Method(lsType, ObfuscatedSymbols.Method_LevelState_AddOnlyOneExecuted, new[] { TypeZXCommand, typeof(bool) });
                        _mLsHasOnlyOne = AccessTools.Method(lsType, ObfuscatedSymbols.Method_LevelState_HasOnlyOneExecuted, new[] { TypeZXCommand });
                    }
                    _mLsSellWood = AccessTools.Method(lsType, ObfuscatedSymbols.Method_LevelState_GetSellFactorWood, Type.EmptyTypes);
                    _mLsSellStone = AccessTools.Method(lsType, ObfuscatedSymbols.Method_LevelState_GetSellFactorStone, Type.EmptyTypes);
                    _mLsSellIron = AccessTools.Method(lsType, ObfuscatedSymbols.Method_LevelState_GetSellFactorIron, Type.EmptyTypes);
                    _mLsSellOil = AccessTools.Method(lsType, ObfuscatedSymbols.Method_LevelState_GetSellFactorOil, Type.EmptyTypes);
                }

                if (TypeZXResourcesCost != null)
                {
                    _mResCostForType = AccessTools.Method(TypeZXResourcesCost, ObfuscatedSymbols.Method_ZXResourcesCost_ForEntityType, new[] { typeof(Type) });
                    _mResCostForEntity = TypeZXEntity != null
                        ? AccessTools.Method(TypeZXResourcesCost, ObfuscatedSymbols.Method_ZXResourcesCost_ForEntity, new[] { TypeZXEntity })
                        : null;
                    _pResGold = TypeZXResourcesCost.GetProperty("Gold", BindingFlags.Public | BindingFlags.Instance);
                    _pResWood = TypeZXResourcesCost.GetProperty("Wood", BindingFlags.Public | BindingFlags.Instance);
                    _pResStone = TypeZXResourcesCost.GetProperty("Stone", BindingFlags.Public | BindingFlags.Instance);
                    _pResIron = TypeZXResourcesCost.GetProperty("Iron", BindingFlags.Public | BindingFlags.Instance);
                    _pResOil = TypeZXResourcesCost.GetProperty("Oil", BindingFlags.Public | BindingFlags.Instance);
                    _pResFood = TypeZXResourcesCost.GetProperty("Food", BindingFlags.Public | BindingFlags.Instance);
                    _pResWorkers = TypeZXResourcesCost.GetProperty("Workers", BindingFlags.Public | BindingFlags.Instance);
                    _pResEnergy = TypeZXResourcesCost.GetProperty("Energy", BindingFlags.Public | BindingFlags.Instance);
                }
                if (TypeCommandCenter != null)
                    _pCcTelescopeEnabled = TypeCommandCenter.GetProperty("TelescopeEnabled", BindingFlags.Public | BindingFlags.Instance);
                if (TypeBuilding != null)
                {
                    BindingFlags bfInst = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                    _fBldgResCost = TypeBuilding.GetField(ObfuscatedSymbols.Field_Building_ResourceCost, bfInst);
                    _pBldgCanSupply = TypeBuilding.GetProperty("CanSupplyResources", bfInst);
                    _pBldgDisabledManual = TypeBuilding.GetProperty("DisabledManually", bfInst);
                    _pBldgTotalFoodSup = TypeBuilding.GetProperty("TotalFoodSupply", bfInst);
                    _pBldgTotalWorkSup = TypeBuilding.GetProperty("TotalWorkersSupply", bfInst);
                    _pBldgTotalEngSup = TypeBuilding.GetProperty("TotalEnergySupply", bfInst);
                    _pBldgTotalWoodSup = TypeBuilding.GetProperty("TotalWoodSupply", bfInst);
                    _pBldgTotalStoneSup = TypeBuilding.GetProperty("TotalStoneSupply", bfInst);
                    _pBldgTotalIronSup = TypeBuilding.GetProperty("TotalIronSupply", bfInst);
                    _pBldgTotalOilSup = TypeBuilding.GetProperty("TotalOilSupply", bfInst);
                    _pBldgTotalGoldSup = TypeBuilding.GetProperty("TotalGoldSupply", bfInst);
                    _pBldgTotalFoodNeed = TypeBuilding.GetProperty("TotalFoodNeeded", bfInst);
                    _pBldgEnhancerCellArea = TypeBuilding.GetProperty("EnhancerCellArea", bfInst);
                    _pBldgUnderEnhancer = TypeBuilding.GetProperty("UnderEnhancerBuilding", bfInst);
                    _fBldgEnhancerCacheIter = TypeBuilding.GetField(ObfuscatedSymbols.Field_Building_EnhancerCacheIter, bfInst);
                }
                Type tSysColonists = GameAssembly.GetType(ObfuscatedSymbols.Type_SysColonists);
                if (tSysColonists != null)
                {
                    _fSysColonistsList = tSysColonists.GetField(ObfuscatedSymbols.Field_SysColonists_List, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    _mSysColonistsRebuild = AccessTools.Method(tSysColonists, ObfuscatedSymbols.Method_SysColonists_RebuildList, Type.EmptyTypes);
                }
                if (TypeZXEntity != null)
                {
                    BindingFlags bfInst = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                    _fEntityCachedColor = TypeZXEntity.GetField(ObfuscatedSymbols.Field_ZXEntity_CachedMinimapColor, bfInst);
                    _fEntityBaseColor = TypeZXEntity.GetField(ObfuscatedSymbols.Field_ZXEntity_BaseMinimapColor, bfInst);
                }
                var dpType = _methodEntityGetDefaultParams?.ReturnType;
                if (dpType != null)
                {
                    _pDefMaxInstances = dpType.GetProperty("MaxInstances", BindingFlags.Public | BindingFlags.Instance);
                    _pDefReturnFactor = dpType.GetProperty("FactorResourcesReturn", BindingFlags.Public | BindingFlags.Instance);
                    _pDefCanEnhance = dpType.GetProperty("CanEnhanceNearBuildings", BindingFlags.Public | BindingFlags.Instance);
                    _pDefResGenTime = dpType.GetProperty("ResourcesGenerationTimeFactor", BindingFlags.Public | BindingFlags.Instance);
                    _pDefConvertResToGold = dpType.GetProperty("ConvertResourcesIntoGold", BindingFlags.Public | BindingFlags.Instance);
                    _pDefColonists = dpType.GetProperty("Colonists", BindingFlags.Public | BindingFlags.Instance);
                    _pDefResStorage = dpType.GetProperty("ResourcesStorage", BindingFlags.Public | BindingFlags.Instance);
                    _pDefGoldGen = dpType.GetProperty("GoldGen", BindingFlags.Public | BindingFlags.Instance);
                    _pDefGoldPerCol = dpType.GetProperty("GoldGenPerColonist", BindingFlags.Public | BindingFlags.Instance);
                    _pDefFoodNeed = dpType.GetProperty("FoodNeeded", BindingFlags.Public | BindingFlags.Instance);
                    _pDefWorkNeed = dpType.GetProperty("WorkersNeeded", BindingFlags.Public | BindingFlags.Instance);
                    _pDefWorkSupply = dpType.GetProperty("WorkersSupply", BindingFlags.Public | BindingFlags.Instance);
                    _pDefEngNeed = dpType.GetProperty("EnergyNeeded", BindingFlags.Public | BindingFlags.Instance);
                    _pDefEngSupply = dpType.GetProperty("EnergySupply", BindingFlags.Public | BindingFlags.Instance);
                    _pDefWoodGen = dpType.GetProperty("WoodGen", BindingFlags.Public | BindingFlags.Instance);
                    _pDefStoneGen = dpType.GetProperty("StoneGen", BindingFlags.Public | BindingFlags.Instance);
                    _pDefIronGen = dpType.GetProperty("IronGen", BindingFlags.Public | BindingFlags.Instance);
                    _pDefOilGen = dpType.GetProperty("OilGen", BindingFlags.Public | BindingFlags.Instance);
                    _pDefResCollectRadius = dpType.GetProperty("ResourceCollectionRadius", BindingFlags.Public | BindingFlags.Instance);
                    _pDefGoldCost = dpType.GetProperty("GoldCost", BindingFlags.Public | BindingFlags.Instance);
                    _pDefLevel = dpType.GetProperty("Level", BindingFlags.Public | BindingFlags.Instance);
                    _pDefMinColonists = dpType.GetProperty("MinColonistsRequisite", BindingFlags.Public | BindingFlags.Instance);
                    _pDefBuildingRequisite = dpType.GetProperty("BuildingRequisite", BindingFlags.Public | BindingFlags.Instance);
                    _pDefEntityName = dpType.GetProperty("Name", BindingFlags.Public | BindingFlags.Instance);
                    _pDefPower = dpType.GetProperty("Power", BindingFlags.Public | BindingFlags.Instance);
                    _pDefDisableWithoutEnergy = dpType.GetProperty("DisableWithoutEnergy", BindingFlags.Public | BindingFlags.Instance);
                    _pDefCanBeDestroyed = dpType.GetProperty("CanBeDestroyed", BindingFlags.Public | BindingFlags.Instance);
                    _pDefCanBeRepaired = dpType.GetProperty("CanBeRepaired", BindingFlags.Public | BindingFlags.Instance);
                    _pDefBuildingTimeFactor = dpType.GetProperty("BuildingTimeFactor", BindingFlags.Public | BindingFlags.Instance);
                    _pDefLife = dpType.GetProperty("Life", BindingFlags.Public | BindingFlags.Instance);
                    _propDefCanEnterInBuildings = dpType.GetProperty("CanEnterInBuildings", BindingFlags.Public | BindingFlags.Instance);
                }
                TypeCUnitsHolder = GameAssembly.GetType(ObfuscatedSymbols.Type_CUnitsHolder);
                if (TypeCUnitsHolder != null)
                {
                    _propUnitsHolderSlots = TypeCUnitsHolder.GetProperty("Slots", BindingFlags.Public | BindingFlags.Instance);
                    _propUnitsHolderTotalSlots = TypeCUnitsHolder.GetProperty("NTotalSlots", BindingFlags.Public | BindingFlags.Instance);
                    _propUnitsHolderSlotsUsed = TypeCUnitsHolder.GetProperty("NSlotsUsed", BindingFlags.Public | BindingFlags.Instance);
                }
                _propSelectableEnabled = typeof(CSelectable).GetProperty("Enabled", BindingFlags.Public | BindingFlags.Instance);
                if (TypeZXSystemGameLevel != null)
                {
                    const BindingFlags bfLevel = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                    _fieldLevelSysMouseCell = TypeZXSystemGameLevel.GetField(ObfuscatedSymbols.Field_LevelSys_MouseWorldCell, bfLevel);
                    _fieldLevelSysMouseWorldPos = TypeZXSystemGameLevel.GetField(ObfuscatedSymbols.Field_LevelSys_MouseWorldPos, bfLevel);
                }
                TypeCInfected = GameAssembly.GetType(ObfuscatedSymbols.Type_CInfected);
                _propCInfectedZombiesRaised = TypeCInfected != null
                    ? AccessTools.Property(TypeCInfected, "ZombiesRaised")
                    : null;
                TypeRepair = GameAssembly.GetType(ObfuscatedSymbols.Type_Repair);
                ResolveDXComponentSetEntityLambdas(out var resolvedSetEntityDetach, out var resolvedSetEntityAttach);
                MethodDXComponentSetEntityDetachLambda = resolvedSetEntityDetach;
                MethodDXComponentSetEntityAttachLambda = resolvedSetEntityAttach;
                FieldDXComponentEntity = AccessTools.Field(typeof(DXComponent), "_Entity");
                MethodDXGameRemoveComponentFromList = AccessTools.Method(typeof(DXGame), "RemoveComponentFromList", new[] { typeof(DXComponent) });
                var tCmdComp = GameAssembly.GetType("ZX.Components.CCommandable");
                if (tCmdComp != null && TypeZXEntity != null)
                {
                    _mCCommandableBuildCmds = AccessTools.Method(tCmdComp, ObfuscatedSymbols.Method_CCommandable_BuildAvailableCmds, new[] { TypeZXEntity });
                    _mCCommandableClearQueue = AccessTools.Method(tCmdComp, ObfuscatedSymbols.Method_CCommandable_ClearQueue, Type.EmptyTypes);
                    _fCCommandableStaticCache = AccessTools.Field(tCmdComp, ObfuscatedSymbols.Field_CCommandable_StaticCmdCache);
                }
                if (TypeZXCommand != null)
                {
                    _mCmdGetDefaultParams = AccessTools.Method(TypeZXCommand, ObfuscatedSymbols.Method_ZXEntity_GetDefaultParams, Type.EmptyTypes);
                    var cmdDpType = _mCmdGetDefaultParams?.ReturnType;
                    if (cmdDpType != null)
                        _pCmdDefBuildingRequisite = cmdDpType.GetProperty("BuildingRequisite", BindingFlags.Public | BindingFlags.Instance);
                    _fCmdErrorMsg = TypeZXCommand.GetField(ObfuscatedSymbols.Field_ZXCommand_ErrorMsg, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                }
                if (TypeBuilding != null)
                {
                    _pBldgOnlyOnceCmdsExecuted = TypeBuilding.GetProperty("OnlyOnceCommandsExecuted", BindingFlags.Public | BindingFlags.Instance);
                    _pBldgDisabledNoEnergy = TypeBuilding.GetProperty("DisabledByNoEnoughEnergy", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                }
                TypeSystemForBuildings = GameAssembly.GetType(ObfuscatedSymbols.Type_SystemForBuildings);
                TypeHumanArmyUnit = GameAssembly.GetType(ObfuscatedSymbols.Type_HumanArmyUnit);
                TypeHero = GameAssembly.GetType("ZX.Entities.Hero");
                _pHumanExperience = TypeHuman?.GetProperty("Experience", BindingFlags.Public | BindingFlags.Instance);
                _pHumanIsVeteran = TypeHuman?.GetProperty("IsVeteran", BindingFlags.Public | BindingFlags.Instance);
                if (TypePickableItem != null)
                {
                    _fPickableAlreadyPicked = TypePickableItem.GetField(ObfuscatedSymbols.Field_PickableItem_AlreadyPicked, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    if (TypeHuman != null)
                        _mPickablePick = AccessTools.Method(TypePickableItem, ObfuscatedSymbols.Method_PickableItem_Pick, new[] { TypeHuman });
                }
                if (TypeCResourceGenerator != null)
                {
                    _pResGenCounter = TypeCResourceGenerator.GetProperty("Counter", BindingFlags.Public | BindingFlags.Instance);
                }
                if (TypeZXSystemGameLevel != null)
                {
                    _fLevelSysIsLoadingSave = TypeZXSystemGameLevel.GetField(ObfuscatedSymbols.Field_LevelSys_IsLoadingSave, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                    _fLevelSysArmyUnitSlots = TypeZXSystemGameLevel.GetField(ObfuscatedSymbols.Field_LevelSys_ArmyUnitSlots, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                }
                if (TypeZXEntity != null)
                {
                    _mEntityGetPortraitImage = AccessTools.Method(TypeZXEntity, ObfuscatedSymbols.Method_ZXEntity_GetPortraitImage, Type.EmptyTypes);
                }
                if (TypeTrain != null)
                {
                    _pTrainEntity = AccessTools.Property(TypeTrain, "Entity");
                }
                if (TypeZXCommand != null && TypeZXEntity != null)
                {
                    _mCmdGetCost = AccessTools.Method(TypeZXCommand, ObfuscatedSymbols.Method_ZXCommand_GetCost, new[] { TypeZXEntity });
                    _mCmdGetHelp = AccessTools.Method(TypeZXCommand, ObfuscatedSymbols.Method_ZXCommand_GetHelp, new[] { TypeZXEntity });
                    Type tHelp = _mCmdGetHelp?.ReturnType;
                    if (tHelp != null)
                    {
                        _pHelpError = tHelp.GetProperty("Error", BindingFlags.Public | BindingFlags.Instance);
                        _pHelpResourcesCost = tHelp.GetProperty("ResourcesCost", BindingFlags.Public | BindingFlags.Instance);
                    }
                }
                if (TypeZXMayor != null)
                {
                    _pMayorBonusEntities = TypeZXMayor.GetProperty("BonusEntities", BindingFlags.Public | BindingFlags.Instance);
                    _pMayorBonusTechs = TypeZXMayor.GetProperty("BonusTechnologies", BindingFlags.Public | BindingFlags.Instance);
                    _pMayorExtraGold = TypeZXMayor.GetProperty("ExtraGold", BindingFlags.Public | BindingFlags.Instance);
                    _pMayorExtraWood = TypeZXMayor.GetProperty("ExtraWood", BindingFlags.Public | BindingFlags.Instance);
                    _pMayorExtraStone = TypeZXMayor.GetProperty("ExtraStone", BindingFlags.Public | BindingFlags.Instance);
                    _pMayorExtraIron = TypeZXMayor.GetProperty("ExtraIron", BindingFlags.Public | BindingFlags.Instance);
                    _pMayorExtraOil = TypeZXMayor.GetProperty("ExtraOil", BindingFlags.Public | BindingFlags.Instance);
                    _pMayorNameProp = TypeZXMayor.GetProperty("Name", BindingFlags.Public | BindingFlags.Instance);
                    _pMayorIdProp = TypeZXMayor.GetProperty("ID", BindingFlags.Public | BindingFlags.Instance);
                    _pMayorLevelProp = TypeZXMayor.GetProperty("Level", BindingFlags.Public | BindingFlags.Instance);
                    _pMayorQuoteProp = TypeZXMayor.GetProperty("Quote", BindingFlags.Public | BindingFlags.Instance);
                    _pMayorActiveProp = TypeZXMayor.GetProperty("Active", BindingFlags.Public | BindingFlags.Instance);
                    _pMayorCustomProp = TypeZXMayor.GetProperty("Custom", BindingFlags.Public | BindingFlags.Instance);
                    _pMayorGenderProp = TypeZXMayor.GetProperty("Gender", BindingFlags.Public | BindingFlags.Instance);
                    _pMayorFeaturesProp = TypeZXMayor.GetProperty("Features", BindingFlags.Public | BindingFlags.Instance);
                    _pMayorImageProp = TypeZXMayor.GetProperty("Image", BindingFlags.Public | BindingFlags.Instance);
                }

                Check(TypeZXMapGenerator, "Type RandomMapGenerator");
                Check(_methodMapGeneratorGenerate, "RandomMapGenerator.Generate(ZXRandomLevelParams)");
                Check(TypeCommandCenter, "Type ZX.Entities.CommandCenter");
                Check(TypeRanger, "Type ZX.Entities.Ranger");
                Check(TypeSoldierRegular, "Type ZX.Entities.SoldierRegular");
                Check(_typeZXRandomLevelParams, "Type ZXRandomLevelParams");
                Check(_propRandomParamsNCells, "ZXRandomLevelParams.NCells");
                Check(_propRandomParamsFactorDuration, "ZXRandomLevelParams.FactorGameDuration");
                Check(_propRandomParamsFactorZombiePop, "ZXRandomLevelParams.FactorZombiePopulation");
                Check(_typeZXMapTheme, "Type ZXMapTheme");
                Check(_methodZXMapThemeGetThemes, "ZXMapTheme.GetThemes");
                Check(_propMapThemeDoomVillagesSize, "ZXMapTheme.DoomVillagesSize");
                Check(_propMapThemeNumTreasures, "ZXMapTheme.NumTreasures");
                Check(_propMapThemeNumSuppyFood, "ZXMapTheme.NumSuppyFood");
                Check(_propMapThemeNumSuppyEnergy, "ZXMapTheme.NumSuppyEnergy");
                Check(_propMapThemeNumInfectedGiants, "ZXMapTheme.NumInfectedGiants");
                Check(_propMapThemeNumInfectedMutants, "ZXMapTheme.NumInfectedMutants");
                Check(_propMapThemeInfectedFactor, "ZXMapTheme.InfectedFactor");
                Check(_typeZXLevelExtension, "Type ZXLevelExtension");
                Check(_propLevelExtMapDrawer, "ZXLevelExtension.MapDrawer");
                Check(_propLevelExtLevelEvents, "ZXLevelExtension.LevelEvents");
                Check(_propLevelExtHideEnemies, "ZXLevelExtension.HideEnemiesIfNotWatched");
                Check(_propLevelExtColonistsFromTrain, "ZXLevelExtension.ColonistsFromTrain");
                Check(_methodLevelExtGetCurrent, "ZXLevelExtension.Current");
                Check(TypeLocomotive, "Type Locomotive");
                Check(_propLocomotiveCarriages, "Locomotive.Carriages");
                Check(TypeCInvisibleWhenNotWatched, "Type CInvisibleWhenNotWatched");
                Check(_methodCInvisibleUpdateOpacity, "CInvisibleWhenNotWatched.UpdateOpacity");
                Check(_methodCInvisibleOnUpdate, "CInvisibleWhenNotWatched.OnUpdate");
                Check(_typeZXMapDrawer, "Type ZXMapDrawer");
                Check(_propMapDrawerExtraEntities, "ZXMapDrawer.ExtraEntities");
                Check(_propMapDrawerLayerTerrain, "ZXMapDrawer.LayerTerrain");
                Check(_propMapDrawerLayerObjects, "ZXMapDrawer.LayerObjects");
                Check(_propMapDrawerNCells, "ZXMapDrawer.NCells");
                Check(_typeZXLevelEvent, "Type ZXLevelEvent");
                Check(_methodLevelEventScalePop, "ZXLevelEvent.ScalePopulation");
                Check(_propLevelEventStartTimeH, "ZXLevelEvent.StartTimeH");
                Check(_propLevelEventGameTimeH, "ZXLevelEvent.GameTimeH");
                Check(_propLevelEventFinalSwarm, "ZXLevelEvent.FinalSwarm");
                Check(_propLevelEventAllInfectedToCC, "ZXLevelEvent.AllInfectedToCommandCenter");
                Check(_propLevelStateExtraWorkers, "ZXLevelState.CommandCenterExtraWorkers");
                Check(_propLevelStateExtraFood, "ZXLevelState.CommandCenterExtraFood");
                Check(_methodLevelStateRecalcResources, "ZXLevelState.RecalcResources");
                Check(_propGameStateRandom, "ZXGameState.Random");
                Check(_methodLevelSysCapturePanorama, "ZXSystemGameLevel.CapturePanorama");
                Check(_methodLevelSysEnterGameView, "ZXSystemGameLevel.EnterGameView");
                Check(_propLevelStateEndStatus, "ZXLevelState.EndStatus");
                Check(_fieldLevelSysGameEnded, "ZXSystemGameLevel.GameEndedFlag");
                Check(_fieldLevelSysScreenAnim, "ZXSystemGameLevel.ScreenAnim");
                Check(_methodLevelSysTriggerGameEnd, "ZXSystemGameLevel.TriggerGameEnd");
                Check(_methodLevelSysShowSurvivalEnd, "ZXSystemGameLevel.ShowSurvivalEnd");
                Check(_methodLevelSysShowCampaignEnd, "ZXSystemGameLevel.ShowCampaignEnd");
                Check(_methodGameShowMayorSelection, "ZXGame.ShowMayorSelection");
                Check(_typeZXGameState, "Type ZXGameState");
                Check(_methodLevelSysRefreshSelectionGroupsHud, "ZXSystemGameLevel.RefreshSelectionGroupsHud");
                Check(_methodLevelStateGetSelectionGroups, "ZXLevelState.GetSelectionGroups");
                Check(_typeKeyboardBindingsManager, $"Type KeyboardBindingsManager ({ObfuscatedSymbols.Type_KeyboardBindingsManager})");
                Check(_methodKeyboardIsKeyForCommand, "KeyboardBindingsManager.IsKeyForCommand");
                Check(TypeCUnitsHolder, "Type ZX.Components.CUnitsHolder");
                Check(_propUnitsHolderSlots, "CUnitsHolder.Slots");
                Check(_propUnitsHolderTotalSlots, "CUnitsHolder.NTotalSlots");
                Check(_propUnitsHolderSlotsUsed, "CUnitsHolder.NSlotsUsed");
                Check(_propDefCanEnterInBuildings, "ZXEntityDefaultParams.CanEnterInBuildings");
                Check(_fieldLevelSysMouseCell, "ZXSystemGameLevel.MouseWorldCell");
                Check(_fieldLevelSysMouseWorldPos, "ZXSystemGameLevel.MouseWorldPos");
                Check(_fieldLevelSysBuildAreaCursor, "ZXSystemGameLevel.BuildAreaCursor");
                Check(_typeOCellAreaCursor, "Type ZX.GUI.OCellAreaCursor");
                Check(_fieldCursorLastEnergyCell, "OCellAreaCursor.LastEnergyCell");
                Check(_methodCursorClearEnergyPreview, "OCellAreaCursor.ClearEnergyPreview");
                Check(_methodCursorUpdateVisual, "OCellAreaCursor.UpdateVisual");
                Check(_typeZXOrder, "Type ZX.Commands.ZXOrder");
                Check(_ctorZXOrder, "ZXOrder..ctor(ZXCommand, ZXCommandTarget)");
                Check(_typeCBuildable, "Type ZX.Components.CBuildable");
                Check(_propCBuildableFactor, "CBuildable.BuildingFactor");
                Check(_propCBuildableMode, "CBuildable.BuildMode");
                Check(_propStructureIsBeingBuilt, "Structure.IsBeingBuilt");
                Check(_propStructureIsBeingRepaired, "Structure.IsBeingRepaired");
                Check(_methodBuildingRecalcResources, "Building.RecalcResources");
                Check(_methodStructureUpdateEnabled, "Structure.UpdateEnabled");
                Check(_methodLevelStateRecordEntityCreated, "ZXLevelState.RecordEntityCreated");
                Check(_methodLevelSysRefreshCmdPanel, "ZXSystemGameLevel.RefreshCmdPanel");
                Check(_methodLevelSysMarkSelectionChanged, "ZXSystemGameLevel.MarkSelectionChanged");
                Check(_propEntityTeam, "ZXEntity.Team");
                Check(_propEntityRelation, "ZXEntity.Relation");
                Check(_propZxEntityBodyCollisionMask, "ZXEntity.BodyCollisionMask");
                Check(_propZxEntityLastTimeAttacked, "ZXEntity.LastTimeAttacked");
                Check(_propCLifeHasFullLife, "CLife.HasFullLife");
                Check(_propMovableTargetPosProp, "CMovable.TargetPosition");
                Check(_propMovableIsJumping, "CMovable.IsJumping");
                Check(_propMovableJumpDestiny, "CMovable.JumpDestiny");
                Check(_fieldMovableMovementMode, "CMovable.MovementMode");
                Check(_propMovablePath, "CMovable.Path");
                Check(_fieldMovablePendingPath, "CMovable.PendingPathRequest");
                Check(_fieldMovablePendingPathResult, "CMovable.PendingPathResult");
                Check(_fieldMovableLastEvaluatedTarget, "CMovable.LastEvaluatedTarget");
                Check(_fieldMovableDirectPathFlag, "CMovable.DirectPathFlag");
                Check(_fieldMovableTargetPos, "CMovable.TargetPosition field");
                Check(_propMovableMinDist, "CMovable.MinDistanceWithTarget");
                Check(_propMovableNTries, "CMovable.NTriesToImproveMinDistanceWithTarget");
                Check(_propMovableTimeTargetPos, "CMovable.TimeTargetPositionChanged");
                Check(_fieldMovableStuckTs5s, "CMovable.StuckTimestamp5s");
                Check(_fieldMovableStuckTs2s, "CMovable.StuckTimestamp2s");
                Check(_fieldMovableStuckTs1s, "CMovable.StuckTimestamp1s");
                Check(_fieldMovableStuckPos5s, "CMovable.StuckPos5s");
                Check(_fieldMovableStuckPos2s, "CMovable.StuckPos2s");
                Check(_fieldMovableStuckPos1s, "CMovable.StuckPos1s");
                Check(_typeZXSystemMapLayers, "Type ZXSystemMapLayers");
                Check(_fieldMapLayersCurrent, "ZXSystemMapLayers.Current");
                Check(_fieldMapLayersEnergyGrid, "ZXSystemMapLayers.EnergyGrid");
                Check(_fieldMapLayersEnergyFrontier, "ZXSystemMapLayers.EnergyFrontier");
                Check(_fieldMapLayersEnergySources, "ZXSystemMapLayers.EnergySources");
                Check(_fieldMapLayersEnergyLastIdx, "ZXSystemMapLayers.EnergyLastIdx");
                Check(_fieldMapLayersEnergyInitDone, "ZXSystemMapLayers.EnergyInitDone");
                Check(_fieldMapLayersEnergyLock, "ZXSystemMapLayers.EnergyLock");
                Check(_propMapLayersNEnergyChanges, "ZXSystemMapLayers.NEnergyMapChanges");
                Check(_propMapLayersLayerEnergyUpdated, "ZXSystemMapLayers.LayerEnergyUpdated");
                Check(_methodMapLayersRebuildEnergyGrid, "ZXSystemMapLayers.RebuildEnergyGrid");
                Check(_methodMapLayersHasPathToAnyCC, "ZXSystemMapLayers.HasPathToAnyCC");
                Check(_methodMapLayersHasPathBetween, "ZXSystemMapLayers.HasPathBetween");
                Check(TypeCEnergyTransferer, "Type CEnergyTransferer");
                Check(_methodEnergyTransfererUpdateGrid, "CEnergyTransferer.UpdateGrid");
                Check(_fieldEnergyTransfererLastCell, "CEnergyTransferer.LastCell");
                Check(_fieldEnergyTransfererIsActive, "CEnergyTransferer.IsActive");
                Check(_fieldBuildingHasEnergyConn, "Building.HasEnergyConnection");
                Check(_methodBuildingRefreshEnergy, "Building.RefreshEnergy");
                Check(_methodLevelSysIsCellPlayableForEnergy, "ZXSystemGameLevel.IsCellPlayableForEnergy");
                Check(_typeZXComboBox, "Type ZX.GUI.ZXComboBox");
                Check(TypeCNeutralJoinable, "Type CNeutralJoinable");
                Check(TypeCLife, "Type CLife");
                Check(TypeOEntityMeter, "Type ZX.GUI.OEntityMeter");
                Check(MethodCLifeUpdateSceneObjParallel, "CLife.UpdateSceneObjectParallel");
                Check(MethodCLifeIsShowAllMeters, "CLife.IsShowAllMeters");
                Check(MethodCLifeSetShowAllMeters, "CLife.SetShowAllMeters");
                Check(FieldCLifeEntityMeter, "CLife.EntityMeter");
                Check(FieldOEntityMeterEntity, "OEntityMeter.Entity");
                Check(MethodOEntityMeterOnRender, "OEntityMeter.OnRender");
                Check(FieldLevelSysMouseEntity, "ZXSystemGameLevel.MouseEntity");
                Check(FieldLevelSysOWorld, "ZXSystemGameLevel.OWorld");
                Check(MethodLevelSysOnSceneRightClick, "ZXSystemGameLevel.OnSceneRightClick");
                Check(TypeTrain, "Type ZX.Commands.Train");
                Check(TypeUpgrade, "Type ZX.Commands.Upgrade");
                Check(_fieldLevelStateCachedCC, "ZXLevelState.CachedCC");
                Check(_methodLevelStateRefreshCCCell, "ZXLevelState.RefreshCCCell");
                Check(_propLevelStateCurrentCCCell, "ZXLevelState.CurrentCommandCenterCell");
                Check(_propLevelStateInfectedDestiny, "ZXLevelState.DefaultCellInfectedDestiny");
                Check(_propLevelStateScriptVars, "ZXLevelState.ScriptVariables");
                Check(_fieldLevelSysCurrentCC, "ZXSystemGameLevel.CurrentCommandCenter");
                Check(_propBuildingInfected, "Building.Infected");
                Check(_propDefaultParamsEnergyRadius, "ZXEntityDefaultParams.EnergyTransferRadius");
                Check(_typeBData, "Type ZX.Behaviours.BData");
                Check(_methodBDataGetOwner, "BData.GetOwner");
                Check(_propBDataTargetPos, "BData.TargetPosition");
                Check(_propBDataLastEnemy, "BData.LastEnemyPosition");
                Check(TypeTechnology, "Type ZX.Commands.Technology");
                Check(TypeUndoBuilding, "Type ZX.Commands.UndoBuilding");
                Check(TypeDestroy, "Type ZX.Commands.Destroy");
                Check(TypeInteract, "Type ZX.Commands.Interact");
                Check(TypeCResourceGenerator, "Type ZX.Components.CResourceGenerator");
                Check(TypePickableItem, "Type ZX.Entities.PickableItem");
                Check(TypeTheGreatTelescope, "Type ZX.Entities.TheGreatTelescope");
                Check(TypeTheAcademy, "Type ZX.Entities.TheAcademy");
                Check(TypeTheSpire, "Type ZX.Entities.TheSpire");
                Check(TypeWoodWorkshop, "Type ZX.Entities.WoodWorkshop");
                Check(TypeStoneWorkshop, "Type ZX.Entities.StoneWorkshop");
                Check(TypeFoundry, "Type ZX.Entities.Foundry");
                Check(TypeTheCrystalPalace, "Type ZX.Entities.TheCrystalPalace");
                Check(TypeTheTransmutator, "Type ZX.Entities.TheTransmutator");
                Check(TypeTheVictorious, "Type ZX.Entities.TheVictorious");
                Check(TypeTechGreatTelescope, "Type ZX.Commands.TechTheGreatTelescope");
                Check(TypeTechSoldierAcademy, "Type ZX.Commands.TechTheSoldierAcademy");
                Check(TypeTechElectricSpire, "Type ZX.Commands.TechTheElectricSpire");
                Check(TypeZXResourcesCost, "Type ZX.ZXResourcesCost");
                Check(TypeZXMayor, "Type ZX.ZXMayor");
                Check(_fLsWood, "ZXLevelState.Wood field");
                Check(_fLsGold, "ZXLevelState.Gold field");
                Check(_fLsStorage, "ZXLevelState.ResourceStorage field");
                Check(_pLsOnlyOneCmds, "ZXLevelState.OnlyOneExecutedCommandsFinished");
                Check(_mLsAddOnlyOne, "ZXLevelState.AddOnlyOneExecuted");
                Check(_mLsHasOnlyOne, "ZXLevelState.HasOnlyOneExecuted");
                Check(_mLsRecalculate, "ZXLevelState.Recalculate");
                Check(_mLsSetEnhancerBuildings, "ZXLevelState.SetEnhancerBuildings");
                Check(_mLsGetEnhancerBuildings, "ZXLevelState.GetEnhancerBuildings");
                Check(_pBldgEnhancerCellArea, "Building.EnhancerCellArea");
                Check(_pBldgUnderEnhancer, "Building.UnderEnhancerBuilding");
                Check(_fBldgEnhancerCacheIter, "Building._UnderEnhancerBuildingIterationUpdated");
                Check(_fSysColonistsList, "SysColonists._WorkingBuildings");
                Check(_mSysColonistsRebuild, "SysColonists.UpdateWorkingBuildings");
                Check(_mLsAddWoodMarket, "ZXLevelState.AddWoodWithMarket");
                Check(_mLsAddGoldDirect, "ZXLevelState.AddGoldDirect");
                Check(_mLsConsumeCost, "ZXLevelState.ConsumeCost");
                Check(_mLsAddCost, "ZXLevelState.AddCost");
                Check(_mResCostForType, "ZXResourcesCost.ForEntityType");
                Check(_mResCostForEntity, "ZXResourcesCost.ForEntity");
                Check(_mCmdGetHelp, "ZXCommand.GetHelp");
                Check(_pCcTelescopeEnabled, "CommandCenter.TelescopeEnabled");
                Check(_fBldgResCost, "Building.ResourceCost field");
                Check(_pDefMaxInstances, "ZXEntityDefaultParams.MaxInstances");
                Check(_pDefMinColonists, "ZXEntityDefaultParams.MinColonistsRequisite");
                Check(_pDefBuildingRequisite, "ZXEntityDefaultParams.BuildingRequisite");
                Check(_pDefWorkSupply, "ZXEntityDefaultParams.WorkersSupply");
                Check(_mCmdGetDefaultParams, "ZXCommand.GetDefaultParams");
                Check(_pCmdDefBuildingRequisite, "ZXCommandDefaultParams.BuildingRequisite");
                Check(_fCmdErrorMsg, "ZXCommand.ErrorMsg");
                Check(_pBldgOnlyOnceCmdsExecuted, "Building.OnlyOnceCommandsExecuted");
                Check(_mCmdGetCost, "ZXCommand.GetCost");
                Check(_propMapThemeNumDoomVillages, "ZXMapTheme.NumDoomVillages");
                Check(_propMapDrawerLayerZombies, "ZXMapDrawer.LayerZombies");
                Check(_propLevelEventNTimesTriggered, "ZXLevelEvent.NTimesTriggered");
                Check(_propLevelEventShowCountdown, "ZXLevelEvent.ShowCountdown");
                Check(_propLevelEventMaxRepetitions, "ZXLevelEvent.MaxRepetitions");
                Check(_propLevelEventAttackCC, "ZXLevelEvent.AttackCommandCenter");
                Check(_propLevelEventCurrentUnitGenerators, "ZXLevelEvent.CurrentUnitGenerators");
                Check(_propLevelEventCurrentIDGenerators, "ZXLevelEvent.CurrentIDGenerators");
                Check(_typeCUnitGenerator, "Type ZX.Components.CUnitGenerator");
                Check(_propUnitGenConfigName, "CUnitGenerator.Configuration.Name");
                Check(_propGenReqIDEvent, "GenerationRequest.IDEvent");
                Check(_propGenReqCount, "GenerationRequest.Count");
                Check(_propGenReqGenSpeed, "GenerationRequest.GenerationSpeed");
                Check(_propGenReqMaxDispersion, "GenerationRequest.MaxCellDispersionGeneration");
                Check(_propGenReqGenSeed, "GenerationRequest.GenerationSeed");
                Check(_methodGenReqGetTemplate, "GenerationRequest.GetTemplate");
                Check(_methodGenReqSetTemplate, "GenerationRequest.SetTemplate");
                Check(_typeCInfectionNest, "Type ZX.Components.CInfectionNest");
                Check(_propInfectionNestFactor, "CInfectionNest.Configuration.InfectedFactor");
                Check(_typeCMiniMapInfo, "Type ZX.Components.CMiniMapInfo");
                Check(_propZombieCellsAwayRoaming, "Zombie.CellsAwayCommandCenterWhenRoaming");
                Check(TypeZombieGiant, "Type ZX.Entities.ZombieGiant");
                Check(TypeZombieMutant, "Type ZX.Entities.ZombieMutant");
                Check(TypeZombieStrongA, "Type ZX.Entities.ZombieStrongA");
                Check(TypeZombieVenom, "Type ZX.Entities.ZombieVenom");
                Check(TypeZombieHarpy, "Type ZX.Entities.ZombieHarpy");
                Check(TypeZombieWeakB, "Type ZX.Entities.ZombieWeakB");
                Check(TypeZombieWeakC, "Type ZX.Entities.ZombieWeakC");
                Check(TypeZombieMediumB, "Type ZX.Entities.ZombieMediumB");
                Check(TypeZombieWorkerB, "Type ZX.Entities.ZombieWorkerB");
                Check(_methodCatalogDoomNestLarge, "Catalog.DoomNestLarge");
                Check(_methodCatalogDoomNestMedium, "Catalog.DoomNestMedium");
                Check(_methodCatalogDoomNestSmall, "Catalog.DoomNestSmall");
                Check(_methodCLifeApplyDamage, "CLife.ApplyDamage");
                Check(_fieldWorldGridEntitiesAtCell, "DXWorldGrid._EntitiesAtCell");
                Check(_pDefPower, "ZXEntityDefaultParams.Power");
                Check(_pDefDisableWithoutEnergy, "ZXEntityDefaultParams.DisableWithoutEnergy");
                Check(_pDefEngSupply, "ZXEntityDefaultParams.EnergySupply");
                Check(_pBldgDisabledNoEnergy, "Building.DisabledByNoEnoughEnergy");
                Check(TypeSystemForBuildings, "Type ZX.Entities.SystemForBuildings");
                Check(TypeHumanArmyUnit, "Type ZX.Entities.HumanArmyUnit");
                Check(TypeHero, "Type ZX.Entities.Hero");
                Check(_pHumanExperience, "Human.Experience");
                Check(_pHumanIsVeteran, "Human.IsVeteran");
                Check(_fPickableAlreadyPicked, "PickableItem.AlreadyPicked");
                Check(_mPickablePick, "PickableItem.Pick(Human)");
                Check(_pResGenCounter, "CResourceGenerator.Counter");
                Check(_fLevelSysIsLoadingSave, "ZXSystemGameLevel.IsLoadingSave");
                Check(_fLevelSysArmyUnitSlots, "ZXSystemGameLevel.ArmyUnitSlots");
                Check(_mEntityGetPortraitImage, "ZXEntity.GetPortraitImage");
                Check(_pTrainEntity, "Train.Entity");
                Check(TypeCInfected, "Type ZX.Components.CInfected");
                Check(_propCInfectedZombiesRaised, "CInfected.ZombiesRaised");
                Check(TypeRepair, "Type ZX.Commands.Repair");
                Check(_mCCommandableBuildCmds, "CCommandable.BuildAvailableCommands");
                Check(_mCCommandableClearQueue, "CCommandable.ClearQueue");
                Check(_fCCommandableStaticCache, "CCommandable.StaticCommandsCache");
                Check(_pDefCanBeDestroyed, "ZXEntityDefaultParams.CanBeDestroyed");
                Check(_pDefCanBeRepaired, "ZXEntityDefaultParams.CanBeRepaired");
                Check(_pDefBuildingTimeFactor, "ZXEntityDefaultParams.BuildingTimeFactor");
                Check(_pDefLife, "ZXEntityDefaultParams.Life");
                Check(MethodDXComponentSetEntityDetachLambda, "DXComponent.<set_Entity> detach lambda");
                Check(MethodDXComponentSetEntityAttachLambda, "DXComponent.<set_Entity> attach lambda");
                Check(FieldDXComponentEntity, "DXComponent._Entity");
                Check(MethodDXGameRemoveComponentFromList, "DXGame.RemoveComponentFromList");

                TypeZXFileInfo = GameAssembly.GetType(ObfuscatedSymbols.Type_ZXFileInfo);
                TypeZXModFile = GameAssembly.GetType(ObfuscatedSymbols.Type_ZXModFile);
                TypeZXModFileCustomLevel = GameAssembly.GetType(ObfuscatedSymbols.Type_ZXModFileCustomLevel);
                _methodZXFileInfoRead = TypeZXFileInfo != null
                    ? AccessTools.Method(TypeZXFileInfo, ObfuscatedSymbols.Method_ZXFileInfo_Read, new[] { typeof(string) })
                    : null;
                Type zxFileBaseType = TypeZXModFile?.BaseType;
                _methodZXFileRead = zxFileBaseType != null
                    ? AccessTools.Method(zxFileBaseType, ObfuscatedSymbols.Method_ZXFile_Read, new[] { typeof(string) })
                    : null;
                _methodZXFileWrite = zxFileBaseType != null
                    ? AccessTools.Method(zxFileBaseType, ObfuscatedSymbols.Method_ZXFile_Write, new[] { typeof(string) })
                    : null;

                Check(TypeZXFileInfo, "Type ZX.ZXFileInfo");
                Check(TypeZXModFileCustomLevel, "Type ZX.ZXModFileCustomLevel");
                Check(_methodZXFileInfoRead, "ZXFileInfo.Read");
                Check(_methodZXFileRead, "ZXFile<ZXModFile>.Read");
                Check(_methodZXFileWrite, "ZXFile<ZXModFile>.Write");

                // 15. Co-op Extended Tech Tree (Doc 25) Bindings
                TypeSoldiersCenter = GameAssembly.GetType(ObfuscatedSymbols.Type_SoldiersCenter);
                TypeAdvancedUnitCenter = GameAssembly.GetType(ObfuscatedSymbols.Type_AdvancedUnitCenter);
                TypeShockingTower = GameAssembly.GetType(ObfuscatedSymbols.Type_ShockingTower);
                TypeEnergyWoodTower = GameAssembly.GetType(ObfuscatedSymbols.Type_EnergyWoodTower);
                TypeOilPlatform = GameAssembly.GetType(ObfuscatedSymbols.Type_OilPlatform);
                TypeTechShockingTower = GameAssembly.GetType(ObfuscatedSymbols.Type_TechShockingTower);
                TypeZXCommandDefaultParams = GameAssembly.GetType(ObfuscatedSymbols.Type_ZXCommandDefaultParams);
                TypeZXHelp = GameAssembly.GetType(ObfuscatedSymbols.Type_ZXHelp);

                _fZXGameLanguage = TypeZXGame?.GetField(ObfuscatedSymbols.Field_ZXGame_Language, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                _mCmdSetDefaultParams = TypeZXCommand != null && TypeZXCommandDefaultParams != null
                    ? AccessTools.Method(TypeZXCommand, ObfuscatedSymbols.Method_ZXCommand_SetDefaultParams, new[] { TypeZXCommandDefaultParams })
                    : null;
                _mCmdRefreshCostCache = TypeZXCommand != null
                    ? AccessTools.Method(TypeZXCommand, ObfuscatedSymbols.Method_ZXCommand_RefreshCostCache, Type.EmptyTypes)
                    : null;
                _mLevelSysEnqueueNotif = TypeZXSystemGameLevel != null
                    ? AccessTools.Method(TypeZXSystemGameLevel, ObfuscatedSymbols.Method_LevelSys_EnqueueNotification, new[] { typeof(Point?), typeof(string), typeof(Color), typeof(DXProjectImage) })
                    : null;
                _mLevelSysEnqueueNotifWithAction = TypeZXSystemGameLevel != null
                    ? AccessTools.Method(TypeZXSystemGameLevel, ObfuscatedSymbols.Method_LevelSys_EnqueueNotification, new[] { typeof(string), typeof(Color), typeof(DXProjectImage), typeof(Action) })
                    : null;
                _pCmdId = TypeZXCommand?.GetProperty("ID", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (TypeZXCommandDefaultParams != null)
                {
                    BindingFlags bfInst2 = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                    _pCmdDefOrder = TypeZXCommandDefaultParams.GetProperty("Order", bfInst2);
                    _pCmdDefPanelPos = TypeZXCommandDefaultParams.GetProperty("PanelPosition", bfInst2);
                    _pCmdDefDesc = TypeZXCommandDefaultParams.GetProperty("Description", bfInst2);
                    _pCmdDefAvailableFor = TypeZXCommandDefaultParams.GetProperty("AvailableFor", bfInst2);
                    _pCmdDefShowAsCmd = TypeZXCommandDefaultParams.GetProperty("ShowAsCommand", bfInst2);
                    _pCmdDefOnlyOne = TypeZXCommandDefaultParams.GetProperty("OnlyOneExecution", bfInst2);
                    _pCmdDefBuildTimeFactor = TypeZXCommandDefaultParams.GetProperty("BuildingTimeFactor", bfInst2);
                    _pCmdDefGoldCost = TypeZXCommandDefaultParams.GetProperty("GoldCost", bfInst2);
                    _pCmdDefWoodCost = TypeZXCommandDefaultParams.GetProperty("WoodCost", bfInst2);
                    _pCmdDefStoneCost = TypeZXCommandDefaultParams.GetProperty("StoneCost", bfInst2);
                    _pCmdDefIronCost = TypeZXCommandDefaultParams.GetProperty("IronCost", bfInst2);
                    _pCmdDefOilCost = TypeZXCommandDefaultParams.GetProperty("OilCost", bfInst2);
                    _pCmdDefDefaultValues = TypeZXCommandDefaultParams.GetProperty("DefaultValues", bfInst2);
                    _pCmdDefTimePreAction = TypeZXCommandDefaultParams.GetProperty("TimePreAction", bfInst2);
                    _pCmdDefTimeAction = TypeZXCommandDefaultParams.GetProperty("TimeAction", bfInst2);
                    _pCmdDefTimePostAction = TypeZXCommandDefaultParams.GetProperty("TimePostAction", bfInst2);
                    _pCmdDefTimeLoad = TypeZXCommandDefaultParams.GetProperty("TimeLoad", bfInst2);
                    _pCmdDefAttackAreaType = TypeZXCommandDefaultParams.GetProperty("AttackAreaType", bfInst2);
                    _pCmdDefEffectRadius = TypeZXCommandDefaultParams.GetProperty("EffectRadius", bfInst2);
                }
                _pHelpExtraDesc = TypeZXHelp?.GetProperty("ExtraDescription", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                var entDefType = _methodEntityGetDefaultParams?.ReturnType;
                if (entDefType != null)
                {
                    BindingFlags bfInst3 = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                    _pDefDefaultValues = entDefType.GetProperty("DefaultValues", bfInst3);
                    _pDefWalkSpeed = entDefType.GetProperty("WalkSpeed", bfInst3);
                    _pDefRunSpeed = entDefType.GetProperty("RunSpeed", bfInst3);
                    _pDefVenomDamageFactor = entDefType.GetProperty("VenomDamageFactor", bfInst3);
                    _pDefArmor = entDefType.GetProperty("Armor", bfInst3);
                    _pDefDeffensesLife = entDefType.GetProperty("DeffensesLife", bfInst3);
                    _pDefHeight = entDefType.GetProperty("Height", bfInst3);
                    _pDefInfectable = entDefType.GetProperty("Infectable", bfInst3);
                    _pDefExtraUnitsWhenInfected = entDefType.GetProperty("ExtraUnitsWhenInfected", bfInst3);
                    _propDefEmpirePointsCost = entDefType.GetProperty("EmpirePointsCost", bfInst3);
                }

                Check(TypeSoldiersCenter, "Type ZX.Entities.SoldiersCenter");
                Check(TypeAdvancedUnitCenter, "Type ZX.Entities.AdvancedUnitCenter");
                Check(TypeShockingTower, "Type ZX.Entities.ShockingTower");
                Check(TypeEnergyWoodTower, "Type ZX.Entities.EnergyWoodTower");
                Check(TypeOilPlatform, "Type ZX.Entities.OilPlatform");
                Check(TypeTechShockingTower, "Type ZX.Commands.TechShockingTower");
                Check(TypeZXCommandDefaultParams, "Type ZX.ZXCommandDefaultParams");
                Check(TypeZXHelp, "Type ZX.ZXHelp");
                Check(_fZXGameLanguage, "ZXGame.Language static field");
                Check(_mCmdSetDefaultParams, "ZXCommand.SetDefaultParams");
                Check(_mCmdRefreshCostCache, "ZXCommand.RefreshCostCache");
                Check(_pCmdDefAttackAreaType, "ZXCommandDefaultParams.AttackAreaType");
                Check(_pCmdDefEffectRadius, "ZXCommandDefaultParams.EffectRadius");
                Check(_pDefInfectable, "ZXEntityDefaultParams.Infectable");
                Check(_pDefExtraUnitsWhenInfected, "ZXEntityDefaultParams.ExtraUnitsWhenInfected");
                Check(_mLevelSysEnqueueNotif, "ZXSystemGameLevel.EnqueueNotification");
                Check(_mLevelSysEnqueueNotifWithAction, "ZXSystemGameLevel.EnqueueNotification(Action)");
                Check(_pLsMayorStates, "ZXLevelState.MayorStates");
                Check(_pMayorImageProp, "ZXMayor.Image");
                Check(_pCmdId, "ZXCommand.ID");
                Check(_pCmdDefPanelPos, "ZXCommandDefaultParams.PanelPosition");
                Check(_pCmdDefAvailableFor, "ZXCommandDefaultParams.AvailableFor");
                Check(_pCmdDefOnlyOne, "ZXCommandDefaultParams.OnlyOneExecution");
                Check(_pCmdDefGoldCost, "ZXCommandDefaultParams.GoldCost");
                Check(_pCmdDefBuildTimeFactor, "ZXCommandDefaultParams.BuildingTimeFactor");
                Check(_pCmdDefTimePreAction, "ZXCommandDefaultParams.TimePreAction");
                Check(_pCmdDefTimeAction, "ZXCommandDefaultParams.TimeAction");
                Check(_pCmdDefTimePostAction, "ZXCommandDefaultParams.TimePostAction");
                Check(_pCmdDefTimeLoad, "ZXCommandDefaultParams.TimeLoad");
                Check(_pHelpExtraDesc, "ZXHelp.ExtraDescription");
                Check(_pDefDefaultValues, "ZXEntityDefaultParams.DefaultValues");
                Check(_pDefWalkSpeed, "ZXEntityDefaultParams.WalkSpeed");
                Check(_pDefRunSpeed, "ZXEntityDefaultParams.RunSpeed");
                Check(_pDefVenomDamageFactor, "ZXEntityDefaultParams.VenomDamageFactor");
                Check(_pDefArmor, "ZXEntityDefaultParams.Armor");
                Check(_pDefDeffensesLife, "ZXEntityDefaultParams.DeffensesLife");
                Check(_propDefEmpirePointsCost, "ZXEntityDefaultParams.EmpirePointsCost");

                // 16. Multi-Faction Ally Alert & Minimap Blink Isolation Bindings
                Type tBuilderSysCheck = GameAssembly.GetType(ObfuscatedSymbols.Type_ZXSystemBuilder);
                Type tMapLayersCheck = GameAssembly.GetType(ObfuscatedSymbols.Type_ZXSystemMapLayers);
                Check(tBuilderSysCheck != null && TypeZXEntity != null
                    ? AccessTools.Method(tBuilderSysCheck, ObfuscatedSymbols.Method_SystemBuilder_NotifyEntityAttacked, new[] { TypeZXEntity })
                    : null, "ZXSystemBuilder.NotifyEntityAttacked");
                Check(tBuilderSysCheck != null && TypeZXEntity != null
                    ? AccessTools.Method(tBuilderSysCheck, ObfuscatedSymbols.Method_SystemBuilder_NotifyBuildingInfected, new[] { TypeZXEntity })
                    : null, "ZXSystemBuilder.NotifyBuildingInfected");
                Check(tMapLayersCheck != null
                    ? AccessTools.Method(tMapLayersCheck, ObfuscatedSymbols.Method_MapLayers_PaintEntityMinimap, new[] { typeof(Rectangle), typeof(Color) })
                    : null, "ZXSystemMapLayers.PaintEntityMinimap(Rectangle,Color)");
                Check(tMapLayersCheck != null
                    ? AccessTools.Method(tMapLayersCheck, ObfuscatedSymbols.Method_MapLayers_PaintEntityMinimap, new[] { typeof(Point), typeof(Color) })
                    : null, "ZXSystemMapLayers.PaintEntityMinimap(Point,Color)");
                Check(_fEntityCachedColor, "ZXEntity.CachedMinimapColor");
                Check(_fEntityBaseColor, "ZXEntity.BaseMinimapColor");
                Check(FindMinimapColorGetter(TypeZXEntity), "ZXEntity.get_MinimapColor");
                if (_methodMapLayersRepaintEntities == null)
                    ModLogger.Warn("[GameBridge] ZXSystemMapLayers.RepaintEntities method not resolved by IL fingerprint; immediate minimap faction refresh skipped.");

                // 17. Late-Game Swarm Algorithmic Optimization Suite Bindings (Section 28)
                Type tMovSwarmCheck = GameAssembly.GetType("ZX.Components.CMovable");
                Type tSpriteCheck = GameAssembly.GetType("ZX.Components.CSprite");
                Type tSpriteAnimCheck = GameAssembly.GetType("ZX.Components.SpriteAnimation");
                Type tUnitGenCheck = GameAssembly.GetType(ObfuscatedSymbols.Type_CUnitGenerator);
                Type tLevelEventCheck = GameAssembly.GetType(ObfuscatedSymbols.Type_ZXLevelEvent);
                BindingFlags bfSwarm = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                Check(tMovSwarmCheck != null ? AccessTools.Method(tMovSwarmCheck, ObfuscatedSymbols.Method_CMovable_OnUpdate, Type.EmptyTypes) : null, "CMovable.OnUpdate");
                Check(tMovSwarmCheck != null ? AccessTools.Method(tMovSwarmCheck, ObfuscatedSymbols.Method_CMovable_StartUpdatePhysics, Type.EmptyTypes) : null, "CMovable.StartUpdatePhysics");
                Check(tMovSwarmCheck != null ? AccessTools.Method(tMovSwarmCheck, ObfuscatedSymbols.Method_CMovable_StepAngle, Type.EmptyTypes) : null, "CMovable.StepAngle");
                Check(tMovSwarmCheck != null ? AccessTools.Method(tMovSwarmCheck, ObfuscatedSymbols.Method_CMovable_CheckDiagCorner, Type.EmptyTypes) : null, "CMovable.CheckDiagCorner");
                Check(tMovSwarmCheck != null ? AccessTools.Method(tMovSwarmCheck, ObfuscatedSymbols.Method_CMovable_GetCellPoint, new[] { typeof(Point) }) : null, "CMovable.GetCellPoint");
                Check(tMovSwarmCheck?.GetField(ObfuscatedSymbols.Field_CMovable_PathList, bfSwarm), "CMovable._path");
                Check(tMovSwarmCheck?.GetField(ObfuscatedSymbols.Field_CMovable_BellFactor, bfSwarm), "CMovable._bellFactor");
                Check(tMovSwarmCheck?.GetField(ObfuscatedSymbols.Field_CMovable_MovementMode, bfSwarm), "CMovable._mode");
                Check(tMovSwarmCheck?.GetField(ObfuscatedSymbols.Field_CMovable_AppliedMass, bfSwarm), "CMovable._appliedMass");
                Check(tMovSwarmCheck?.GetField(ObfuscatedSymbols.Field_CMovable_BaseMass, bfSwarm), "CMovable._baseMass");
                Check(tMovSwarmCheck?.GetField(ObfuscatedSymbols.Field_CMovable_PopWaypointNextTick, bfSwarm), "CMovable._popWaypointNextTick");
                Check(tMovSwarmCheck?.GetField(ObfuscatedSymbols.Field_CMovable_Enable, bfSwarm), "CMovable._enable");
                Check(tMovSwarmCheck?.GetField(ObfuscatedSymbols.Field_CMovable_FastCornerGuard, bfSwarm), "CMovable._fastCornerGuard");
                Check(tMovSwarmCheck?.GetField(ObfuscatedSymbols.Field_CMovable_CurrentSpeed, bfSwarm), "CMovable._currentSpeed");
                Check(TypeZXEntity != null ? AccessTools.Method(TypeZXEntity, ObfuscatedSymbols.Method_ZXEntity_GetSprite, Type.EmptyTypes) : null, "ZXEntity.GetSprite");
                Check(TypeZXEntity != null ? AccessTools.Method(TypeZXEntity, ObfuscatedSymbols.Method_ZXEntity_CanAttackTarget, new[] { typeof(DXEntity) }) : null, "ZXEntity.CanAttackTarget");
                Check(tSpriteCheck?.GetField(ObfuscatedSymbols.Field_CSprite_CurrentAnim, bfSwarm), "CSprite._currentAnim");
                Check(tSpriteCheck?.GetField(ObfuscatedSymbols.Field_CSprite_AnimProgress, bfSwarm), "CSprite._animProgress");
                Check(tSpriteAnimCheck != null ? AccessTools.Method(tSpriteAnimCheck, ObfuscatedSymbols.Method_SpriteAnim_GetProgress, new[] { typeof(int) }) : null, "SpriteAnimation.GetProgress");
                Check(tUnitGenCheck != null ? AccessTools.Method(tUnitGenCheck, ObfuscatedSymbols.Method_CUnitGenerator_OnUpdate, Type.EmptyTypes) : null, "CUnitGenerator.OnUpdate");
                Check(tLevelEventCheck != null ? AccessTools.Method(tLevelEventCheck, ObfuscatedSymbols.Method_ZXLevelEvent_Trigger, Type.EmptyTypes) : null, "ZXLevelEvent.Trigger");

                // 28. WorldSpawnScheduler & Campaign Helpers (Dual-Runtime Verification)
                Type tInfectionNestCheck = GameAssembly.GetType(ObfuscatedSymbols.Type_CInfectionNest);
                Type tInfectedHoleCheck = GameAssembly.GetType("ZX.Entities.InfectedHole");
                Type tCampaignCheck = GameAssembly.GetType("ZX.ZXCampaign");
                Check(TypeZXEntity != null ? AccessTools.DeclaredMethod(TypeZXEntity, ObfuscatedSymbols.Method_ZXEntity_SpawnInfectedUnits, Type.EmptyTypes) : null, "ZXEntity.SpawnInfectedUnits");
                Check(TypeZXEntity != null ? AccessTools.DeclaredMethod(TypeZXEntity, ObfuscatedSymbols.Method_ZXEntity_DetectCellWithActivity, Type.EmptyTypes) : null, "ZXEntity.DetectCellWithActivity");
                Check(tInfectionNestCheck, "Type ZX.Components.CInfectionNest");
                Check(tInfectionNestCheck != null ? AccessTools.DeclaredMethod(tInfectionNestCheck, ObfuscatedSymbols.Method_CInfectionNest_OnUpdate, Type.EmptyTypes) : null, "CInfectionNest.OnUpdate");
                Check(tInfectionNestCheck != null ? AccessTools.DeclaredMethod(tInfectionNestCheck, ObfuscatedSymbols.Method_CInfectionNest_GenerateUnits, new[] { typeof(float) }) : null, "CInfectionNest.GenerateUnits");
                Check(tInfectionNestCheck != null ? AccessTools.DeclaredMethod(tInfectionNestCheck, ObfuscatedSymbols.Method_CInfectionNest_SpawnToScene) : null, "CInfectionNest.SpawnToScene");
                Check(tInfectedHoleCheck, "Type ZX.Entities.InfectedHole");
                Check(tInfectedHoleCheck != null ? AccessTools.DeclaredMethod(tInfectedHoleCheck, ObfuscatedSymbols.Method_InfectedHole_GenerateInfected, Type.EmptyTypes) : null, "InfectedHole.GenerateInfected");
                Check(GameAssembly.GetType("ZX.MsgEntityDamaged"), "Type ZX.MsgEntityDamaged");
                Check(tCampaignCheck, "Type ZX.ZXCampaign");
                Check(tCampaignCheck != null ? AccessTools.DeclaredMethod(tCampaignCheck, ObfuscatedSymbols.Method_ZXCampaign_GetAll, Type.EmptyTypes) : null, "ZXCampaign.GetAll");
                Check(tCampaignCheck != null ? AccessTools.DeclaredMethod(tCampaignCheck, ObfuscatedSymbols.Method_ZXCampaign_LoadAll, Type.EmptyTypes) : null, "ZXCampaign.LoadAll");

                // 29. Stage B Determinism Bindings (AOE, Fire, ZXExplosion, ShockingTower, Retaliation, CWall/Gate)
                Check(TypeDeffensiveStructure, "Type ZX.Entities.DeffensiveStructure");
                Check(_fieldWorldGridLocksEntitiesAtCell, "DXWorldGrid._LocksEntitiesAtCell");
                Check(GameAssembly.GetType("ZX.Entities.Fire"), "Type ZX.Entities.Fire");
                Check(GameAssembly.GetType("ZX.ZXExplosion"), "Type ZX.ZXExplosion");
                Check(GameAssembly.GetType("ZX.Entities.ShockingTower"), "Type ZX.Entities.ShockingTower");
                Check(ResolveZXCommandGetTargetsMethod(), "ZXCommand.GetTargetsInAttackArea");
                Check(ResolveZombieOnAttackedMethod(), "Zombie.OnAttacked");
                Check(ResolveCEntityWatcherAlertOnAttackMethod(), "CEntityWatcher.AlertOnAttack");
                Check(ResolveCEntityWatcherGetWallInRouteMethod(), "CEntityWatcher.GetWallInRoute");
                Check(GetCWallPlacementGridField(), "CWall.WallGrid(bool[,])");
                ResolveGatePhysicsRebuildTargets(out MethodInfo gateRebuildMethod, out FieldInfo gatePillarA, out FieldInfo gatePillarB, out MethodInfo gateIsRotatedGetter);
                Check(ResolveGateVisualUpdateMethod(), "Gate.RefreshVisualAndPhysics");
                Check(gateRebuildMethod, "Gate.RebuildPhysics");
                Check(gatePillarA, "Gate.PillarBodyA");
                Check(gatePillarB, "Gate.PillarBodyB");
                Check(gateIsRotatedGetter, "Gate.get_IsRotated");
                Check(ResolveCWallRefreshVisualMethod(), "CWall.RefreshWallPieces");
                Check(ResolveLevelSysSelectCommandCenterMethod(), "ZXSystemGameLevel.SelectCommandCenter");
                Check(_fieldPostMethodsPendingQueue, "DXPostMethodManager._PendingMethods");

                // 30. Stage C Save/Load Precision & Target Normalization Bindings
                Check(TypePickableItem, "Type ZX.Entities.PickableItem");
                Check(_fieldBDataActionTarget, "BData.SerialActionTarget");
                Check(_fieldCmdTargetEntityRef, "ZXCommandTarget.SerEntityRef");

                // 31. Campaign Hub (Out-of-Match Co-op Sync) Bindings
                ResolveAndCheckCampaignHubBindings(Check);

                // 32. Universal Custom Level Scripts, Popups & Author SDK Bindings
                ResolveAndCheckCustomLevelBindings(Check);

                RecordValidationSummary(missingCount, verifiedCount);
                if (missingCount == 0)
                {
                    TryCompileFastCommandDelegates();
                    TryCompileFastPerfDelegates();
                    TryCompileCoopTechFastDelegates();
                    ModLogger.InfoImmediate($"[GameBridge] ALL BINDINGS VERIFIED SUCCESSFULLY (0 missing, verified={verifiedCount}).");
                    IsInitialized = true;
                    return true;
                }
                else
                {
                    ModLogger.Error($"[GameBridge] Binding validation failed with {missingCount} missing symbol(s)!");
                    return false;
                }
            }
            catch (Exception ex)
            {
                ModLogger.Error("[GameBridge] Exception during InitializeAndValidate", ex);
                return false;
            }
        }
    }
}
