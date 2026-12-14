namespace DiskAtlas.Core.Search;

/// <summary>
/// Initial-letter table generated offline (pypinyin standard readings plus polyphones, 6798 GB2312 characters).
/// Entries pair a character with its initials (several for polyphones). Regenerate with tools/gen_pinyin_table.py, do not edit by hand.
/// Used only by the second-pass initials search, never on the hot path.
/// </summary>
public static class PinyinTable
{
    public const int EntryCount = 6798;

    private const string Data =
        "啊ae阿ae埃az挨a哎a唉a哀a皑a癌ay蔼a矮a艾ay碍a爱a隘ae鞍a氨a安a俺ay按a暗a岸a胺ae案a肮agh昂ay盎a凹aw敖a熬a翱a袄a傲a奥ay懊ay澳ay芭bp捌b扒bp叭bp吧bp笆b八b疤b巴b拔bf跋b靶b把bp耙" +
        "bp坝b霸bp罢b爸b白b柏b百bm摆b佰bm败b拜b稗b斑b班b搬bs扳bp般bp颁b板b版b扮bfh拌bp伴bp瓣b半bp办b绊b邦b帮b梆b榜bp膀bp绑b棒b磅bp蚌bfp镑b傍bp谤b苞bp胞bp包bfp褒b剥bp薄b雹b保b堡b" +
        "p饱b宝b抱bp报b暴bp豹b鲍b爆b杯b碑b悲b卑bp北b辈b背b贝b钡b倍bp狈b备b惫b焙b被bp奔bf苯b本b笨b崩b绷b甭bq泵blp蹦b迸b逼b鼻b比bp鄙b笔b彼b碧b蓖b蔽bp毕b毙b毖b币by庇bp痹b闭b敝b弊b必b辟b" +
        "mp壁b臂b避b陛b鞭b边b编b贬b扁bp便bp变b卞bp辨bp辩b辫b遍b标b彪b膘bp表b鳖b憋b别b瘪b彬b斌b濒b滨b宾b摈b兵b冰bn柄b丙b秉b饼b炳b病b并b玻b菠b播b拨b钵b波b博b勃b搏b铂b箔b伯bm帛b舶b脖b膊bl" +
        "p渤b泊bp驳b捕b卜bp哺bf补b埠b不bf布b步b簿b部bp怖b擦c猜c裁c材c才cz财c睬c踩ck采c彩c菜c蔡cs餐cs参cs蚕ct残c惭c惨c灿c苍c舱c仓c沧c藏cz操c糙c槽cz曹c草cz厕cs策c侧cz册cz测c层c蹭c插c" +
        "z叉c茬c茶c查cz碴c搽c察c岔c差cj诧c拆c柴cz豺c搀c掺cs蝉c馋c谗c缠c铲c产c阐c颤cz昌c猖c场c尝c常c长cz偿c肠c厂achy敞cz畅c唱c倡c超ct抄cs钞c朝cz嘲cz潮c巢c吵cm炒c车cj扯c撤c掣c彻c澈c郴" +
        "cl臣c辰c尘c晨c忱cd沉c陈c趁cnz衬c撑c称c城c橙cd成c呈ck乘cs程c惩c澄cd诚c承cz逞cy骋c秤cp吃cq痴c持c匙cs池ct迟c弛c驰c耻c齿c侈c尺c赤c翅c斥cz炽c充c冲c虫ch崇c宠c抽c酬c畴c踌c稠cdt愁" +
        "cjq筹c仇cjq绸c瞅c丑c臭cx初c出c橱c厨c躇c锄c雏c滁c除csz楚c础c储c矗c搐c触c处c揣cdtz川c穿cy椽c传cz船c喘c串cgq疮c窗c幢cz床c闯c创c吹c炊c捶cd锤c垂cz春c椿c醇c唇cz淳cz纯c蠢c戳c绰c" +
        "疵cjz茨c磁c雌c辞c慈c瓷c词c此c刺cq赐c次cz聪c葱c囱c匆c从cz丛c凑c粗c醋cz簇c促c蹿c篡c窜c摧cz崔c催c脆c瘁c粹cs淬cz翠c村c存c寸c磋c撮cz搓c措cz挫cz错c搭dt达dt答d瘩d打d大dt呆abd歹de" +
        "傣d戴d带d殆d代d贷d袋d待d逮d怠dy耽d担dj丹d单cds郸d掸ds胆dt旦d氮d但dty惮d淡dty诞d弹dt蛋d当d挡d党d荡d档d刀d捣d蹈d倒d岛d祷d导d到d稻d悼d道d盗d德d得d的d蹬d灯d登d等d瞪d凳d邓ds堤dst" +
        "w低d滴d迪d敌dh笛d狄dt涤d翟dz嫡d抵dqz底d地d蒂d第d帝d弟dt递d缔d颠d掂d滇dtz碘d点d典dt靛d垫d电d佃dt甸dsty店d惦d奠dtz淀d殿d碉d叼d雕d凋d刁d掉dn吊d钓d调dt跌dt爹d碟ds蝶dt迭dy谍d" +
        "叠d丁dz盯cd叮d钉d顶d鼎dz锭d定d订d丢d东d冬d董dz懂d动d栋d侗dt恫dt冻d洞dt兜d抖d斗dz陡d豆d逗dqtz痘d都d督d毒d犊d独d读d堵dz睹d赌d杜dt镀d肚d度dz渡d妒d端d短d锻d段d断d缎d堆dz兑dr队d" +
        "对d墩d吨dt蹲cdqz敦dtz顿d囤dt钝d盾dsy遁dqx掇dz哆cdz多d夺d垛d躲d朵d跺d舵d剁d惰dt堕dh蛾ey峨e鹅e俄e额e讹e娥e恶ew厄e扼e遏e鄂e饿e恩e而en儿er耳er尔e饵e洱e二e贰e发f罚f筏f伐f乏f阀" +
        "f法f珐f藩f帆f番bfp翻f樊f矾f钒f繁fp凡f烦f反f返f范f贩f犯f饭f泛f坊f芳f方fpw肪f房fp防f妨f仿fp访f纺f放f菲f非f啡bfp飞f肥bf匪f诽f吠f肺fp废f沸f费f芬f酚f吩fp氛f分f纷f坟f焚f汾fp粉f奋f" +
        "k份bf忿f愤f粪f丰f封bf枫f蜂f峰f锋f风f疯f烽f逢fp冯fp缝f讽f奉f凤f佛bf否fp夫f敷f肤f孵f扶fp拂bfp辐f幅bf氟f符f伏f俘f服bf浮f涪fp福f袱f弗f甫fp抚f辅f俯f釜f斧f脯fp腑f府f腐f赴f副fp覆f" +
        "赋f复f傅f付f阜f父f腹f负f富f讣f附bf妇f缚f咐f噶g嘎g该g改g概gj钙g盖g溉gx干ag甘gh杆g柑gq竿g肝g赶gq感gh秆g敢g赣g冈g刚g钢g缸g肛g纲g岗g港gh杠g篙g皋gh高g膏g羔g糕g搞gkq镐gh稿g告gj哥g" +
        "歌g搁g戈g鸽g胳g疙gy割g革gj葛g格ghl蛤egh阁g隔gjr铬g个g各g给gj根g跟g耕g更g庚g羹gl埂g耿g梗g工g攻g功g恭g龚g供g躬g公g宫g弓g巩g汞g拱gj贡g共gh钩g勾g沟g苟g狗g垢g构g购g够g辜g菇g咕g箍g" +
        "估g沽g孤g姑g鼓g古gk蛊g骨g谷gly股g故g顾g固g雇gh刮g瓜g剐g寡g挂g褂g乖g拐g怪g棺g关g官g冠g观g管g馆g罐g惯g灌gh贯g光g广agy逛gk瑰g规g圭g硅gh归g龟gjq闺g轨g鬼g诡g癸g桂g柜gj跪g贵g刽g辊g" +
        "滚g棍agh锅g郭g国g果gl裹g过g哈hst骸gh孩h海h氦h亥hj害h骇h酣h憨h邯h韩h含h涵h寒h函h喊hjk罕h翰h撼h捍ghx旱h憾dh悍h焊h汗gh汉h夯bh杭hk航h壕h嚎h豪h毫h郝hs好h耗hm号hx浩gh呵ahk喝hk" +
        "y荷h菏gh核ghk禾h和h何h合gh盒ah貉hm阂h河h涸h赫hs褐h鹤h贺h嘿hm黑h痕gh很h狠hky恨h哼h亨hpx横gh衡h恒h轰h哄h烘h虹ghj鸿h洪h宏h弘h红gh喉h侯h猴h吼h厚h候h后h呼hx乎h忽h瑚h壶h葫h胡h蝴" +
        "h狐h糊h湖h弧h虎h唬ghx护h互h沪h户h花h哗h华h猾h滑gh画h划gh化h话h槐h徊h怀fh淮h坏hp欢h环h桓h还fh缓h换h患h唤h痪ht豢h焕h涣h宦h幻h荒hk慌h黄h磺ghk蝗h簧h皇hw凰h惶h煌h晃h幌h恍gh谎h灰h" +
        "挥h辉h徽h恢h蛔h回h毁h悔h慧h卉h惠h晦h贿h秽h会hk烩h汇h讳h诲h绘h荤hx昏h婚h魂h浑h混ghk豁h活gh伙h火h获h或hy惑h霍hs货h祸h击j圾j基j机jw畸jq稽jq积jz箕j肌j饥j迹j激j讥j鸡j姬jy绩j缉jq吉" +
        "j极j棘j辑j籍j集j及j急j疾j汲j即j嫉j级j挤j几j脊j己jq蓟j技jq冀j季j伎jqz祭jz剂j悸j济j寄j寂j计j记j既jx忌j际j妓j继j纪j嘉j枷j夹gj佳j家gj加j荚j颊j贾gj甲j钾j假gjx稼j价j架j驾j嫁j歼j监j" +
        "坚j尖j笺j间j煎j兼j肩jx艰j奸gj缄j茧cj检j柬j碱jx硷j拣j捡j简j俭j剪j减j荐j槛jk鉴j践j贱j见jx键j箭j件jm健j舰j剑j饯j渐j溅j涧j建j僵j姜j将jq浆j江j疆j蒋j桨j奖j讲j匠j酱j降jx蕉jq椒j礁j焦j" +
        "q胶jx交j郊j浇j骄j娇j嚼j搅j铰j矫j侥jy脚j狡jx角gjl饺j缴jz绞j剿cj教j酵j轿j较j叫j窖jz揭hjq接cjsx皆j秸j街j阶j截j劫j节j桔jx杰j捷cjq睫js竭j洁j结j解jx姐jxz戒j藉j芥gj界j借j介gj疥" +
        "j诫j届j巾j筋jq斤j金j今j津j襟j紧j锦j仅fjn谨j进j靳j晋j禁j近j烬j浸jq尽j劲j荆j兢j茎j睛j晶j鲸j京j惊jl精jq粳j经j井j警j景jy颈gj静j境j敬j镜j径j痉j靖j竟j竞j净cj炯j窘j揪j究j纠j玖j韭j久j" +
        "灸j九j酒j厩j救j旧j臼j舅j咎gj就j疚j鞠jq拘gj狙j疽j居j驹j菊j局j咀jz矩j举j沮jz聚j拒j据j巨jq具j距j踞j锯j俱j句gjq惧j炬j剧j捐jy鹃j娟j倦j眷j卷gjq绢j撅gj攫j抉j掘jk倔j爵j觉j决j诀j绝j均" +
        "jy菌j钧j军j君j峻j俊djs竣j浚cjx郡j骏j喀k咖gjk卡kq咯gkl开k揩jk楷jk凯k慨k刊k堪ck勘k坎k砍k看k康k慷k糠k扛gk抗gk亢gk炕hk考k拷k烤k靠k坷jk苛hk柯k棵k磕k颗k科k壳kq咳ghk可gk渴hjk" +
        "克k刻k客kq课k肯k啃k垦ky恳k坑k吭hk空k恐k孔k控kq抠k口k扣k寇k枯gk哭k窟k苦ghk酷k库k裤k夸k垮k挎k跨k胯k块ky筷k侩k快k宽k款kx匡kw筐k狂jk框k矿k眶k旷k况k亏ky盔k岿k窥k葵k奎k魁k傀gk馈k愧" +
        "k溃hk坤k昆hk捆hk困k括gk扩k廓k阔k垃l拉l喇l蜡jlqz腊lx辣l啦l莱l来l赖l蓝l婪l栏l拦l篮l阑l兰l澜l谰l揽l览l懒l缆l烂l滥l琅l榔l狼hl廊l郎l朗l浪l捞l劳l牢l老l佬l姥lm酪l烙l涝l勒l乐ly雷l镭l" +
        "蕾l磊l累l儡l垒l擂l肋jl类l泪l棱cl楞l冷l厘cl梨l犁l黎l篱l狸l离cl漓l理l李l里l鲤l礼l莉cl荔l吏l栗l丽l厉l励l砾l历l利l傈l例l俐l痢l立lw粒l沥l隶dly力l璃l哩lmy俩l联l莲l连l镰l廉l怜l涟l帘c" +
        "l敛l脸l链l恋l炼l练l粮l凉l梁l粱l良l两l辆l量l晾l亮l谅l撩l聊l僚l疗l燎l寥l辽l潦l了l撂l镣l廖l料l列l裂l烈l劣l猎lqx琳l林l磷l霖l临l邻l鳞l淋l凛l赁l吝l拎l玲l菱l零l龄l铃l伶l羚l凌l灵l陵l岭l领" +
        "l另l令l溜l琉l榴l硫cl馏l留l刘l瘤l流l柳l六l龙l聋l咙l笼l窿l隆l垄l拢l陇l楼l娄l搂l篓l漏l陋l芦hl卢l颅l庐l炉l掳l卤lx虏l鲁l麓l碌l露l路l赂l鹿l潞l禄l录l陆l戮l驴l吕l铝l侣l旅l履l屡l缕l虑bl氯" +
        "l律l率ls滤l绿l峦l挛l孪l滦l卵kl乱l掠l略l抡l轮l伦l仑l沦l纶gl论l萝l螺l罗l逻l锣l箩l骡l裸l落l洛l骆l络l妈m麻m玛m码m蚂m马m骂m嘛m吗m埋m买m麦m卖m迈m脉m瞒m馒m蛮m满m蔓mw曼m慢m漫m谩m芒hmw茫" +
        "hm盲m氓m忙m莽m猫m茅m锚m毛m矛m铆m卯m茂m冒m帽m貌m贸m么my玫m枚m梅m酶m霉m煤m没m眉m媒m镁m每m美m昧mw寐m妹m媚m门m闷m们m萌m蒙m檬m盟m锰m猛m梦m孟m眯m醚m靡m糜m迷m谜m弥m米m秘bm觅m泌bm蜜m密m" +
        "幂m棉m眠m绵m冕m免mw勉m娩mw缅m面m苗m描m瞄m藐m秒m渺m庙m妙m蔑m灭m民m抿m皿m敏m悯m闽m明m螟m鸣m铭m名m命m谬m摸m摹m蘑m模m膜m磨m摩m魔m抹m末m莫m墨m默m沫m漠m寞m陌m谋m牟m某m拇m牡m亩m姆m母mw墓" +
        "m暮m幕m募bm慕m木m目m睦m牧m穆m拿n哪n呐n钠n那n娜n纳n氖n乃an奶n耐n奈n南n男n难n囊n挠n脑n恼n闹n淖cnz呢n馁n内nr嫩n能ntx妮n霓n倪n泥n尼n拟n你n匿nt腻n逆n溺nr蔫ny拈dn年n碾n撵n捻n念n娘n" +
        "酿n鸟dn尿ns捏n聂n孽n啮n镊n镍n涅n您n柠cnz狞n凝n宁nz拧n泞nz牛n扭cnz钮n纽n脓n浓n农n弄ln奴n努n怒n女nr暖nx虐n疟ny挪n懦n糯n诺n哦eo欧o鸥o殴o藕o呕o偶o沤o啪p趴p爬p帕mp怕bp琶p拍bp排b" +
        "p牌p徘p湃bp派bmp攀p潘bfp盘p磐p盼fp畔p判p叛p乓p庞p旁bp耪p胖p抛p咆p刨bp炮bp袍bp跑bp泡p呸p胚p培p裴fp赔p陪p配p佩p沛p喷p盆p砰p抨bp烹p澎p彭bp蓬p棚p硼p篷p膨p朋p鹏p捧fp碰p坯hp砒p霹" +
        "p批p披p劈p琵p毗p啤p脾bp疲p皮p匹p痞p僻p屁p譬p篇p偏p片p骗p飘p漂bp瓢p票p撇bp瞥bp拼bp频p贫p品p聘p乒p坪p苹p萍p平bp凭p瓶p评p屏bp坡p泼p颇p婆p破p魄bpt迫p粕p剖p扑p铺p仆p莆fp葡bp菩bp蒲" +
        "bp埔bp朴p圃p普p浦p谱p曝bp瀑bp期jq欺q栖qx戚cq妻q七q凄q漆q柒q沏q其jq棋jq奇ajqy歧q畦q崎qy脐q齐jq旗q祈gq祁qz骑q起q岂kq乞q企q启q契jqx砌q器q气q迄q弃q汽gqy泣lqs讫q掐q恰q洽hq牵" +
        "q扦q钎q铅qy千q迁q签q仟q谦q乾gq黔q钱q钳q前jq潜q遣q浅jq谴q堑q嵌hkq欠q歉q枪q呛q腔kq羌q墙q蔷q强jq抢q橇q锹q敲q悄q桥q瞧q乔q侨q巧q鞘qs撬q翘q峭q俏qx窍q切q茄jq且cjq怯q窃q钦q侵q亲q秦q" +
        "琴q勤q芹q擒q禽q寝q沁q青jq轻q氢q倾q卿q清q擎q晴q氰q情q顷q请q庆q琼q穷q秋q丘q邱q球q求q囚q酋q泅qy趋q区oq蛆jq曲q躯q屈jq驱q渠jq取q娶jqs龋q趣cqz去q圈jq颧q权q醛cq泉q全q痊q拳q犬q券qx劝" +
        "q缺kq炔gqx瘸q却q鹊q榷q确q雀q裙q群q然r燃r冉dnr染r瓤r壤r攘nrx嚷r让r饶r扰ry绕r惹r热r壬r仁r人r忍r韧r任lr认r刃r妊r纫r扔r仍r日r戎r茸r蓉r荣r融r熔r溶r容ry绒r冗r揉r柔r肉r茹r蠕r儒r孺r如" +
        "r辱r乳r汝r入r褥nr软r阮ry蕊jr瑞r锐r闰r润r若r弱r撒s洒csx萨s腮s鳃s塞s赛s三s叁s伞s散s桑s嗓s丧s搔s骚s扫s嫂s瑟s色s涩s森s僧cs莎s砂s杀s刹cs沙s纱s傻s啥s煞s筛s晒s珊s苫cst杉s山s删s煽s衫s" +
        "闪s陕s擅s赡s膳s善s汕s扇s缮s墒s伤s商s赏s晌s上s尚cs裳cs梢sx捎qsx稍s烧s芍dqsx勺dsz韶s少s哨sx邵s绍s奢s赊s蛇csty舌gs舍s赦cs摄s射sy慑s涉ds社s设s砷s申s呻s伸s身js深s娠s绅s神s沈cs" +
        "t审s婶s甚s肾s慎sz渗s声qs生s甥s牲s升s绳s省sx盛cs剩s胜qsx圣ks师s失sy狮s施sy湿s诗s尸s虱s十s石ds拾js时s什s食sy蚀s实s识sz史s矢s使s屎sx驶s始s式st示qsz士s世s柿s事sz拭s誓s逝s势s是" +
        "st嗜s噬s适ks仕s侍s释s饰s氏jsz市fs恃sz室s视s试s收s手s首s守s寿s授s售s受ds瘦s兽s蔬s枢s梳s殊s抒s输s叔s舒sy淑cs疏s书s赎s孰s熟s薯s暑s曙s署s蜀s黍s鼠s属sz术sz述s树s束s戍s竖s墅sy庶sz" +
        "数s漱s恕s刷s耍s摔s衰cs甩s帅s栓qs拴qs霜s双s爽s谁s水s睡s税st吮s瞬s顺s舜s说sy硕s朔s烁s斯s撕sx嘶s思s私s司cs丝s死s肆st寺s嗣s四s伺cs似s饲s巳sy松s耸s怂s颂s送s宋s讼s诵s搜sx艘s擞s嗽s苏" +
        "s酥s俗s素s速s粟s僳s塑s溯s宿qsx诉s肃s酸s蒜s算s虽s隋dst随s绥s髓s碎s岁s穗s遂s隧sz祟s孙s损s笋s蓑s梭sx唆s缩s琐s索s锁s所s塌dt他t它ty她cjt塔dt獭t挞t蹋t踏t胎t苔t抬ct台sty泰t酞t太t态" +
        "t汰t坍t摊t贪t瘫t滩t坛t檀st痰t潭dtxy谭t谈t坦t毯t袒tz碳t探tx叹ty炭t汤st塘t搪t堂t棠t膛t唐t糖t倘ct躺t淌ct趟ctz烫t掏t涛t滔t绦t萄t桃tz逃t淘t陶dty讨t套t特t藤t腾t疼t誊t梯t剔t踢dt锑" +
        "t提cdst题t蹄dt啼t体bct替t嚏t惕t涕t剃t屉t天t添t填ctz田t甜t恬t舔t腆t挑dt条t迢t眺t跳dt贴t铁t帖t厅t听ty烃t汀dt廷t停t亭t庭t挺t艇t通t桐dt酮cdt瞳t同t铜t彤t童tz桶t捅t筒dt统t痛t偷t" +
        "投dt头t透st凸t秃t突t图t徒t途t涂cty屠t土cdt吐t兔ct湍tz团qt推t颓t腿t蜕ty褪t退t吞t屯tz臀t拖ct托t脱t鸵t陀dt驮dt驼t椭t妥t拓tz唾t挖w哇ghw蛙jw洼gw娃gw瓦w袜mw歪w外w豌w弯w湾w玩w顽" +
        "w丸w烷w完kw碗w挽w晚w皖hw惋w宛wy婉w万mw腕w汪hw王wy亡w枉kw网w往w旺w望w忘w妄w威w巍w微w危w韦w违w桅gw围w唯w惟w为w潍w维w苇w萎w委w伟w伪w尾wy纬w未w蔚wy味mw畏w胃w喂w魏w位lw渭w谓w尉wy" +
        "慰w卫w瘟wy温wy蚊w文w闻w纹w吻w稳w紊w问w嗡w翁w瓮w挝wz蜗w涡gw窝w我w斡gw卧w握ow沃w巫w呜w钨w乌w污w诬w屋w无mw芜w梧wy吾wy吴tw毋mw武w五w捂w午w舞w伍w侮w坞w戊w雾w晤w物w勿mw务w悟w误w昔c" +
        "x熙xy析sx西x硒x矽x晰x嘻x吸x锡x牺x稀x息x希x悉x膝x夕xy惜x熄x烯x溪qx汐x犀x檄x袭x席x习x媳x喜cx铣x洗x系jx隙x戏hx细x瞎x虾hx匣x霞x辖x暇jx峡x侠x狭x下x厦sx夏jx吓hx掀hx锨x先x仙x鲜x纤q" +
        "x咸jx贤x衔x舷x闲x涎dxy弦x嫌x显x险x现x献x县x腺x馅x羡xy宪x陷x限wx线x相x厢x镶x香x箱x襄x湘x乡x翔x祥x详x想x响x享x项x巷hx橡x像x向x象x萧x硝qx霄x削qsx哮x嚣ax销x消x宵x淆x晓x小x孝x校jq" +
        "x肖x啸x笑x效x楔x些sx歇xy蝎hx鞋wx协x挟jx携x邪sxy斜cxy胁x谐x写x械x卸x蟹x懈x泄xy泻x谢x屑x薪x芯x锌x欣x辛x新x忻x心x信sx衅x星x腥x猩x惺x兴x刑x型x形x邢gx行hx醒cjx幸nx杏x性x姓sx兄k" +
        "x凶x胸x匈x汹x雄x熊x休x修x羞x朽x嗅x锈x秀x袖x绣x墟x戌qx需nrx虚x嘘sx须x徐x许hx蓄x酗x叙x旭x序x畜cx恤x絮cnx婿x绪x续x轩x喧x宣x悬x旋x玄x选x癣x眩hjx绚x靴x薛x学x穴jx雪x血x勋x熏x循x旬j" +
        "x询x寻x驯x巡sxy殉x汛x训x讯x逊x迅x压y押jxy鸦y鸭y呀xy丫y芽y牙y蚜y崖y衙y涯y雅y哑y亚y讶y焉y咽y阉y烟y淹y盐y严y研xy蜒dy岩y延y言y颜y阎y炎ty沿y奄y掩y眼wy衍y演y艳y堰y燕y厌y砚y雁y唁y彦p" +
        "y焰y宴y谚y验y殃y央y鸯y秧y杨y扬y佯y疡y羊y洋xy阳y氧y仰ay痒y养y样y漾y邀y腰y妖jy瑶y摇y尧y遥y窑y谣y姚ty咬jy舀y药y要y耀y椰y噎sy耶xy爷y野sy冶y也y页y掖y业y叶xy曳y腋y夜y液sy一y壹y医y揖" +
        "jy铱y依y伊y衣y颐y夷y遗wy移cy仪y胰y疑ny沂y宜y姨y彝y椅y蚁y倚jy已sy乙jy矣xy以sy艺y抑y易y邑ey屹gy亿y役y臆y逸y肄sy疫y亦y裔y意y毅y忆y义y益y溢y诣y议y谊y译y异y翼y翌y绎y茵y荫y因y殷y音" +
        "y阴y姻y吟jy银y淫y寅y饮y尹y引y隐y印y英y樱y婴y鹰y应y缨y莹y萤y营y荧y蝇y迎y赢y盈y影y颖y硬gy映y哟y拥y佣y臃y痈y庸y雍y踊y蛹y咏y泳y涌cy永y恿ty勇y用y幽y优y悠y忧y尤y由y邮y铀y犹y油y游ly酉y" +
        "有wy友y右y佑y釉y诱y又y幼y迂y淤y于wxy盂y榆y虞y愚y舆y余txy俞sy逾dy鱼y愉ty渝y渔y隅y予yz娱y雨y与y屿y禹y宇y语y羽hy玉y域y芋xy郁y吁xy遇oy喻y峪y御y愈y欲y狱y育yz誉y浴y寓y裕y预y豫sxy" +
        "驭y鸳y渊y冤y元y垣y袁y原y援hy辕y园wy员y圆y猿y源y缘y远y苑y愿y怨y院y曰y约y越hy跃y钥y岳y粤y月ry悦y阅y耘y云y郧y匀jy陨y允y运y蕴y酝y晕y韵y孕y匝z砸z杂dz栽z哉z灾z宰z载z再z在z咱z攒cz暂z赞" +
        "z赃z脏z葬z遭z糟z凿z藻z枣z早z澡cz蚤z躁z噪z造cz皂z灶z燥sz责z择z则z泽z贼z怎z增cz憎z曾cz赠z扎z喳cz渣z札yz轧gyz铡z闸z眨z栅csz榨z咋z乍z炸z诈z摘z斋z宅cdz窄z债z寨qsz瞻z毡z詹dz粘nz" +
        "沾cdtz盏z斩z辗nz崭z展z蘸z栈z占tz战z站z湛cdjstyz绽z樟z章z彰z漳z张z掌z涨z杖z丈z帐z账z仗z胀z瘴z障z招qsz昭z找hz沼z赵z照z罩z兆z肇z召sz遮z折stz哲z蛰z辙z者z锗z蔗z这z浙z珍z斟z真z甄" +
        "jz砧z臻z贞z针z侦z枕cz疹cz诊z震sz振z镇z阵z蒸z挣z睁z征z狰z争z怔z整z拯z正z政z帧z症z郑z证z芝z枝qz支qz吱qz蜘z知z肢sz脂z汁sxz之z织z职z直z植z殖sz执z值z侄z址z指z止z趾z只z旨z纸z志z挚z" +
        "掷z至dz致z置z帜z峙sz制z智z秩z稚z质z炙z痔z滞z治cz窒dz中z盅cz忠z钟z衷z终z种cz肿z重ctz仲z众yz舟z周z州z洲z诌z粥yz轴z肘z帚z咒z皱z宙z昼z骤z珠z株z蛛z朱sz猪z诸z诛z逐dtz竹z烛cz煮z拄z" +
        "瞩z嘱z主z著cz柱z助cz蛀z贮z铸z筑z住z注z祝cz驻z抓z爪z拽yz专z砖z转z撰sxz赚z篆z桩z庄pz装z妆z撞z壮z状z椎cz锥z追dtz赘z坠z缀z谆z准z捉z拙z卓z桌z琢z茁z酌z啄z着z灼z浊z兹cz咨z资z姿z滋cx" +
        "z淄z孜z紫z仔z籽z滓z子z自z渍z字z鬃z棕z踪z宗z综z总z纵z邹z走z奏cz揍cz租jz足jz卒cz族csz祖jz诅z阻z组z钻z纂z嘴z醉z最cz罪z尊z遵z昨z左z佐z柞z做z作z坐z座z亍c丌jq兀w丐g廿n卅s丕p亘gx丞c" +
        "sz鬲egl孬n噩e丨g禺y丿py匕bp乇tz夭wy爻xy卮z氐dz囟x胤y馗kq毓y睾gh鼗t丶z亟jq鼐n乜mn乩j亓q芈m孛b啬s嘏gj仄z厍s厝cj厣y厥j厮s靥y赝y匚f叵p匦g匮gk匾b赜z卦g卣y刂d刈y刎w刭j刳k刿g剀k剌" +
        "l剞j剡sy剜w蒯k剽bp劂j劁q劐h劓y冂j罔w亻r仃d仉z仂l仨s仡gwy仫m仞r伛y仳bp伢y佤w仵w伥c伧c伉gk伫z佞n佧k攸y佚dy佝gjk佟t佗ty伲n伽gjq佶j佴en侑y侉ehkw侃k侏z佾y佻dtyz侪c佼jx侬n侔m俦" +
        "c俨y俪l俅q俚l俣y俜p俑y俟qs俸bf倩q偌r俳p倬z倏s倮l倭w俾bp倜dtz倌g倥k倨j偾f偃y偕jx偈jq偎w偬cz偻l傥t傧b傩n傺c僖x儆j僭jz僬j僦j僮ctz儇x儋ds仝t氽qt佘s佥q俎z龠y汆c籴dz兮x巽xz黉h馘g" +
        "x冁c夔k勹b匍p訇hj匐f凫f夙s兕s亠t兖y亳b衮g袤m亵x脔jl裒bp禀b嬴y蠃gl羸l冫b冱h冽l冼sx凇s冖m冢z冥m讠y讦j讧h讪s讴o讵j讷n诂g诃h诋d诏z诎q诒y诓k诔l诖g诘j诙h诜s诟g诠q诤z诨h诩x诮q诰g诳k诶e" +
        "诹z诼z诿w谀y谂s谄c谇s谌c谏j谑x谒y谔e谕y谖x谙a谛d谘z谝p谟m谠d谡s谥s谧m谪z谫j谮z谯q谲j谳y谵z谶c卩j卺j阝f阢w阡q阱j阪b阽dy阼z陂bp陉x陔g陟dz陧n陬z陲c陴bp隈w隍h隗gkw隰x邗h邛q邝k邙m邬w" +
        "邡f邴b邳p邶b邺qy邸d邰t郏j郅jz邾z郐k郄qx郇hx郓y郦l郢cy郜g郗cx郛f郫p郯t郾y鄄j鄢y鄞y鄣z鄱p鄯s鄹jz酃l酆f刍c奂h劢m劬q劭s劾hk哿g勐m勖mx勰x叟sx燮x矍j廴y凵kq凼d鬯c厶ms弁bp畚b巯q坌b垩" +
        "es垡f塾s墼j壅wy壑h圩wxy圬w圪gy圳chqz圹k圮p圯y坜l圻qy坂b坩g垅l坫dz垆l坼c坻cd坨ty坭n坶m坳ay垭y垤d垌dt垲k埏sy垧js垴n垓g垠ky埕c埘s埚g埙x埒l垸hy埴z埯ay埸y埤bp埝dn堋bp堍t埽s埭" +
        "d堀k堞d堙y塄l堠h塥g塬y墁m墉y墚l墀c馨x鼙p懿y艹c艽jq艿nr芏d芊q芨j芄w芎qx芑q芗x芙f芫y芸y芾f芰j苈l苊e苣jq芘bp芷z芮r苋x苌c苁c芩qy芴hw芡q芪cq芟sw苄b苎z芤k苡y茉m苷g苤p茏l茇bfp苜m苴b" +
        "cjxz苒r苘q茌c苻fp苓l茑n茚y茆m茔y茕q苠m苕st茜qx荑ty荛r荜b茈cz莒j茼t茴h茱z莛t荞q茯f荏r荇x荃cq荟h荀x茗m荠jq茭jqx茺c茳j荦l荥xy荨qx茛gj荩j荬m荪s荭h荮z莰k荸b莳s莴w莠xy莪e莓m莜dy" +
        "莅l荼csty莶x莩fp荽sw莸y荻d莘sx莞gw莨l莺y莼c菁j萁jq菥sx菘s堇jq萘n萋q菝b菽js菖c萜t萸y萑hz萆bp菔f菟t萏d萃c菸y菹jz菪d菅gj菀wy萦y菰g菡h葜q葑f葚rs葙x葳w蒇c蒈k葺q蒉k葸x萼e葆b葩p葶" +
        "dt蒌l蒎p萱x葭jx蓁qz蓍s蓐r蓦m蒽e蓓b蓊w蒿gh蒺j蓠l蒡bp蒹j蒴s蒗l蓥y蓣y蔌s甍m蔸d蓰x蔹l蔟c蔺l蕖q蔻k蓿sx蓼l蕙h蕈tx蕨j蕤r蕞jz蕺jq瞢m蕃bfp蕲q蕻h薤x薨h薇w薏y蕹wy薮s薜bp薅h薹t薷r薰x藓x" +
        "藁g藜l藿h蘧jq蘅h蘩f蘖bn蘼m廾g弈y夼k奁l耷dz奕y奚x奘z匏p尢wy尥ln尬g尴g扌s扪m抟t抻cs拊bf拚bfp拗any拮j挢j拶z挹y捋l捃j掭t揶y捱a捺n掎jy掴g捭b掬j掊fp捩l掮q掼g揲dsy揸z揠y揿q揄csy揞" +
        "ay揎x摒b揆k掾cy摅s摁e搋cy搛jl搠s搌z搦n搡s摞l撄y摭z撖hq摺lxz撷x撸l撙z撺c擀g擐hjx擗bp擤x擢z攉hq攥z攮n弋y忒t甙d弑s卟bj叱ceh叽j叩k叨dt叻l吒z吖ay吆y呋f呒mw呓y呔dt呖l呃ae吡bp呗" +
        "b呙g吣q吲sy咂z咔kn呷gjx呱g呤l咚d咛n咄d呶n呦y咝s哐kq咭jqx哂s咴h哒d咧l咦xy哓x哔b呲cz咣g哕hy咻x咿y哌gp哙k哚d哜j咩m咪m咤z哝n哏ghn哞m唛m哧chx唠l哽gny唔mnw哳z唢s唣z唏x唑sz唧j唪" +
        "bf啧z喏nr喵m啉l啭z啁dtz啕t唿h啐cez唼qs唷y啖d啵b啶d啷l唳l唰s啜cz喋dqz嗒dt喃n喱l喹k喈jx喁y喟hk啾j嗖s喑y啻cd嗟j喽l喾k喔ow喙hz嗪q嗷a嗉s嘟d嗑hkx嗫n嗬h嗔ct嗦s嗝g嗄asx嗯n嗥h嗲d" +
        "嗳a嗌awy嗍s嗨h嗵t嗤c辔p嘞l嘈c嘌p嘁qz嘤y嘣b嗾s嘀dz嘧m嘭p噘j嘹l噗p嘬cz噍j噢aoy噙q噜l噌c噔d嚆h噤j噱jx噫ay噻s噼p嚅r嚓c嚯hx囔n囗gw囝jny囡n囵l囫h囹l囿y圄y圊q圉y圜hy帏w帙z帔p帑nt帱" +
        "cd帻z帼g帷w幄w幔m幛z幞f幡f岌j屺q岍q岐q岖q岈xy岘x岙a岑c岚l岜b岵h岢k岽d岬j岫x岱d岣g峁m岷m峄y峒dt峤jq峋x峥z崂l崃l崧s崦y崮g崤xy崞g崆k崛jy嵘r崾y崴w崽z嵬w嵛y嵯c嵝l嵫z嵋m嵊cs嵩s嵴j嶂z" +
        "嶙l嶝d豳b嶷ny巅d彳cf彷fp徂c徇x徉y後h徕l徙sx徜c徨h徭y徵cz徼jy衢q彡sx犭q犰q犴ahj犷g犸m狃n狁y狎x狍p狒f狨r狯k狩s狲s狴b狷j猁l狳y猃x狺y狻jsx猗ejwy猓gl猡l猊n猞s猝c猕m猢h猹c猥w猬w猸" +
        "m猱n獐z獍j獗j獠l獬hjx獯x獾hq舛c夥h飧s夤y夂z饣s饧tx饨t饩x饪r饫y饬c饴y饷x饽b馀y馄h馇cz馊s馍m馐x馑j馓s馔z馕n庀p庑w庋g庖p庥x庠x庹t庵aey庾y庳bp赓g廒a廑jq廛c廨x廪l膺y忄x忉d忖c忏cq怃" +
        "w忮qz怄o忡c忤w忾kq怅c怆c忪sz忭b忸n怙ht怵cx怦p怛d怏y怍z怩n怫bf怊c怿y怡y恸t恹y恻c恺k恂sx恪k恽y悖b悚s悭q悝kl悃k悒y悌t悛qx惬q悻x悱f惝ct惘w惆cdq惚h悴c愠wy愦k愕e愣l惴cgz愀q愎b愫s" +
        "慊qx慵y憬j憔q憧cz憷c懔l懵m忝t隳h闩s闫y闱w闳h闵m闶k闼t闾l阃k阄j阆l阈y阊c阋x阌w阍h阏ey阒q阕q阖h阗t阙q阚hk丬q爿pq戕qz氵s汔q汜s汊c沣f沅y沐m沔m沌cdtz汨m汩ghy汴b汶mw沆hk沩w泐l泔gh" +
        "沭s泷ls泸l泱y泗s沲t泠l泖lm泺lp泫jx泮p沱cdt泓h泯m泾j洹h洧w洌l浃j浈z洇y洄h洙z洎j洫xy浍hk洮dty洵x洚hj浏l浒hx浔x洳r涑s浯w涞l涠w浞z涓jxy涔cqz浜b浠x浼m浣h渚z淇q淅x淞s渎d涿z淠p渑m" +
        "s淦gh淝f淙cs渖s涫g渌l涮s渫dqxyz湮y湎m湫jq溲s湟hk溆x湓p湔jqz渲x渥ow湄m滟y溱qz溘k滠s漭m滢y溥bfp溧l溽r溻t溷h滗b溴cx滏f溏t滂p溟m潢gh潆y潇x漤l漕c滹h漯lt漶h潋l潴z漪y漉l漩x澉gh澍" +
        "sz澌s潸s潲s潼ctz潺c濑l濉s澧l澹dst澶cdz濂lx濡enr濮p濞bp濠h濯sz瀚h瀣x瀛y瀹y瀵f灏h灞b宀m宄g宕d宓fm宥y宸c甯n骞q搴q寤w寮l褰q寰hx蹇j謇j辶c迓y迕w迥j迮z迤ty迩e迦jx迳j迨d逅h逄fp逋b" +
        "逦l逑q逍x逖t逡qsx逵k逶w逭h逯dl遄c遑h遒q遐x遨a遘g遢t遛l暹x遴l遽jq邂x邈m邃s邋l彐j彗hs彖st彘z尻k咫z屐j屙e孱cjz屣x屦j羼c弪j弩n弭m艴bfp弼b鬻jyz屮c妁sy妃fp妍y妩w妪y妣b妗jx姊z妫g妞" +
        "hn妤y姒s妲d妯cz姗s妾q娅y娆r姝s娈l姣jx姘p姹c娌l娉p娲w娴x娑s娣d娓w婀e婧j婊b婕jq娼c婢b婵c胬n媪awy媛y婷t婺mw媾g嫫m媲bp嫒a嫔p媸c嫠l嫣y嫱q嫖bp嫦c嫘l嫜z嬉x嬗cs嬖b嬲n嬷m孀s尕g尜g孚f孥" +
        "n孳z孑j孓j孢b驵z驷s驸f驺z驿y驽n骀dt骁x骅h骈p骊l骐q骒k骓z骖c骘z骛w骜a骝l骟s骠bp骢c骣c骥j骧x纟s纡y纣z纥gh纨w纩k纭y纰p纾s绀g绁x绂f绉z绋f绌c绐d绔k绗h绛j绠g绡x绨t绫l绮q绯f绱s绲g缍d绶s" +
        "绺l绻q绾w缁z缂k缃x缇t缈m缋h缌s缏bp缑g缒z缗m缙j缜z缛r缟g缡l缢y缣j缤b缥p缦m缧l缪m缫s缬x缭l缯z缰j缱q缲qs缳h缵z幺my畿j巛cs甾z邕y玎d玑j玮w玢bf玟mw珏j珂k珑l玷d玳d珀p珉m珈j珥e珙g顼x琊y" +
        "珩h珧y珞l玺x珲h琏l琪q瑛y琦q琥h琨k琰y琮c琬w琛c琚j瑁m瑜y瑗hy瑕x瑙n瑷a瑭t瑾j璜h璎y璀c璁c璇x璋z璞p璨c璩q璐l璧b瓒z璺w韪w韫y韬t杌w杓bdsz杞q杈c杩m枥l枇bp杪m杳y枘nr枧j杵c枨c枞cz枭x枋bf" +
        "杷bp杼sz柰n栉z柘z栊l柩j枰p栌l柙jx枵x柚yz枳z柝t栀z柃l枸gjq柢cd栎ly柁dt柽cj栲k栳l桠y桡r桎z桢z桄g桤q梃t栝gkt桕j桦h桁h桧gh桀j栾l桊jq桉a栩xy梵f梏gj桴f桷j梓z桫s棂l楮cz棼f椟d椠q棹" +
        "z椤l棰cd椋l椁g楗j棣dt椐j楱cz椹sz楠n楂cz楝l榄l楫j榀p榘j楸q椴d槌cdz榇c榈l槎c榉j楦x楣m楹y榛z榧f榻t榫s榭x槔g榱c槁gk槊s槟b榕r槠z榍x槿jq樯q槭cqsz樗c樘ct橥z槲h橄g樾y檠jq橐dlt橛j樵" +
        "q檎q橹l樽z樨x橘j橼y檑l檐dy檩l檗b檫cs猷y獒a殁mw殂c殇s殄t殒y殓l殍bp殚d殛j殡b殪y轫r轭e轱g轲k轳l轵z轶y轸z轷h轹l轺y轼s轾z辁q辂l辄z辇n辋w辍c辎z辏c辘l辚l軎w戋j戗q戛gj戟j戢j戡kz戥d戤g戬" +
        "j臧cz瓯o瓴l瓿bp甏b甑z甓p攴p旮gx旯l旰gh昊h昙ty杲g昃z昕x昀y炅gj曷eh昝z昴m昱y昶c昵nz耆qsz晟cjs晔y晁cz晏y晖h晡b晗h晷g暄x暌k暧an暝m暾t曛x曜y曦x曩n贲b贳s贶k贻y贽z赀z赅g赆j赈z赉l赇" +
        "q赍j赕d赙f觇c觊j觋x觌d觎y觏g觐j觑q牮j犟j牝p牦m牯g牾w牿g犄jy犋j犍jq犏p犒k挈jqs挲s掰b搿g擘b耄m毪m毳cqx毽j毵s毹sy氅c氇l氆p氍q氕p氘d氙x氚c氡d氩y氤y氪k氲y攵p敕cs敫jq牍d牒d牖y爰y虢g" +
        "刖y肟w肜cr肓h肼j朊rw肽t肱g肫ctz肭n肴y肷qx胧l胨d胩k胪l胛j胂cs胄z胙z胍gh胗z朐cqx胝cdz胫j胱g胴d胭y脍k脎s胲gh胼p朕z脒m豚dt脶l脞cq脬p脘hw脲n腈j腌ay腓f腴y腙z腚d腱jq腠c腩n腼m腽w腭" +
        "e腧sy塍c媵sy膈g膂l膑b滕t膣z膪cz臌g朦m臊s膻ds臁l膦l欤y欷x欹qy歃sx歆x歙sx飑b飒s飓j飕s飙b飚b殳s彀gk毂g觳hjq斐f齑j斓l於wy旆p旄mw旃z旌j旎n旒l旖y炀y炜w炖dt炝q炻s烀h炷z炫x炱t烨y烊y" +
        "焐w焓h焖m焯cz焱y煳h煜y煨wy煅d煲b煊x煸b煺t熘l熳m熵s熨wy熠y燠ay燔f燧s燹bx爝j爨c灬bh焘dt煦x熹x戾l戽h扃j扈h扉f礻s祀s祆x祉z祛q祜h祓f祚z祢mn祗z祠cs祯z祧t祺q禅cs禊x禚z禧x禳r忑dt忐kt" +
        "怼d恝jq恚h恧n恁nr恙y恣z悫q愆q愍fm慝nt憩q憝d懋m懑m戆gz肀y聿y沓dt泶x淼m矶j矸gh砀d砉hx砗c砘d砑y斫cz砭b砜f砝fgj砹a砺l砻l砟z砼t砥dz砬l砣t砩f硎kx硭m硖x硗q砦z硐dlt硇n硌gl硪ewy碛q" +
        "碓d碚b碇d碜c碡dz碣jky碲d碹x碥b磔z磙g磉s磬q磲q礅d磴d礓j礤c礞m礴b龛k黹xz黻f黼f盱x眄m眍k盹dz眇m眈cd眚s眢y眙cy眭hswx眦z眵c眸m睐l睑j睇dt睃js睚y睨n睢hsw睥p睿r瞍s睽jk瞀mw瞌k瞑m瞟p" +
        "瞠cz瞰k瞵l瞽g町dtz畀b畎q畋t畈f畛z畲s畹wy疃t罘f罡g罟g詈l罨y罴p罱ln罹l羁j罾z盍hk盥g蠲j钅j钆g钇y钋p钊z钌l钍t钏c钐s钔m钗c钕n钚b钛t钜j钣b钤q钫f钪k钭dt钬h钯bp钰y钲z钴g钶k钷p钸b钹b钺y" +
        "钼m钽t钿dt铄s铈s铉x铊t铋b铌n铍p铎d铐k铑l铒e铕y铖c铗j铙n铘y铛cd铞d铟y铠k铢z铤dt铥d铧h铨q铪h铩s铫dy铮z铯s铳c铴t铵a铷r铹l铼l铽t铿k锃z锂l锆g锇e锉c锊l锍l锎k锏j锒l锓q锔j锕a锖q锘n锛b锝d" +
        "锞k锟k锢g锪h锫p锩j锬tx锱z锲q锴k锶s锷e锸c锼s锾h锿a镂l锵q镄f镅m镆m镉g镌j镎n镏l镒y镓j镔b镖b镗t镘m镙l镛y镞z镟x镝d镡ctx镢j镤p镥l镦d镧l镨p镩c镪q镫d镬h镯z镱y镲c镳b锺z矧s矬c雉ksyz秕b秭z" +
        "秣m秫s稆l嵇jx稃f稂l稞hk稔r稹bz稷jz穑s黏n馥bf穰r皈g皎j皓h皙x皤p瓞d瓠gh甬dy鸠j鸢y鸨b鸩z鸪g鸫d鸬l鸲q鸱c鸶s鸸e鸷z鸹g鸺x鸾l鹁b鹂l鹄gh鹆y鹇x鹈t鹉w鹋m鹌a鹎b鹑c鹕h鹗e鹚c鹛m鹜w鹞y鹣j鹦y" +
        "鹧z鹨l鹩l鹪j鹫j鹬y鹱h鹭l鹳g疒n疔dn疖j疠l疝s疬l疣y疳g疴ekq疸d痄z疱p疰z痃x痂j痖y痍y痣z痨l痦pw痤c痫x痧s瘃z痱f痼g痿w瘐y瘀y瘅d瘌l瘗y瘊h瘥c瘘l瘕jx瘙s瘛c瘼m瘢b瘠j癀h瘭b瘰l瘿y瘵jz癃l瘾y" +
        "瘳cl癍b癞l癔y癜d癖p癫d癯q翊y竦s穸x穹kq窀tz窆b窈y窕t窦d窠k窬dy窨xy窭j窳y衤y衩c衲n衽r衿jq袂my袢fp裆d袷jq袼gl裉k裢ls裎c裣l裥j裱b褚cz裼tx裨bp裾j裰d褡d褙b褓b褛l褊bp褴l褫c褶dxz襁" +
        "q襦r襻p疋psy胥x皲j皴c矜gjq耒l耔z耖c耜s耠h耢l耥t耦o耧l耩j耨n耱m耋d耵d聃d聆l聍n聒g聩k聱ay覃qty顸h颀q颃h颉jx颌gh颍y颏k颔h颚e颛z颞n颟m颡s颢h颥r颦p虍h虔q虬q虮j虿c虺h虼g虻m蚨f蚍p蚋r" +
        "蚬x蚝ch蚧j蚣gz蚪d蚓y蚩c蚶h蛄g蚵hk蛎l蚰yz蚺rt蚱z蚯q蛉l蛏c蚴ny蛩gq蛱j蛲n蛭z蛳s蛐q蜓dt蛞ks蛴q蛟j蛘y蛑m蜃s蜇z蛸sx蜈w蜊l蜍cy蜉f蜣q蜻jq蜞q蜥x蜮gy蜚bfp蜾gl蝈g蜴xy蜱mp蜩dt蜷jq蜿w" +
        "螂l蜢m蝽c蝾r蝻n蝠f蝰k蝌k蝮f螋s蝓y蝣y蝼l蝤jqy蝙bp蝥mw螓q螯a螨m蟒m蟆m螈y螅cx螭c螗t螃bp螫sz蟥h螬c螵p螳t蟋x蟓x螽z蟑z蟀s蟊m蟛p蟪h蟠fp蟮s蠖hy蠓m蟾c蠊l蠛m蠡l蠹d蠼jq缶f罂y罄q罅x舐s竺d" +
        "z竽y笈j笃d笄j笕j笊z笫z笏hw筇q笸p笪d笙s笮z笱g笠l笥s笤st笳j笾b笞c筘k筚b筅x筵y筌q筝z筠jy筮s筻g筢p筲s筱x箐jq箦z箧q箸z箬nr箝q箨t箅b箪d箜k箢wy箫x箴jz篑k篁h篌h篝g篚f篥l篦bp篪c簌s篾m篼" +
        "d簏l簖d簋g簟d簪z簦d簸b籁l籀z臾ky舁y舂cz舄qtx臬n衄n舡cx舢s舣y舭b舯z舨b舫f舸g舻l舳z舴z舾x艄s艉w艋m艏s艚c艟ctz艨m衾q袅n袈j裘q裟s襞b羝d羟q羧sz羯j羰t羲x籼x敉m粑b粝l粜t粞x粢cjz粲c粼" +
        "l粽z糁s糇h糌z糍c糈x糅r糗q糨j艮gh暨j羿y翎l翕x翥z翡f翦j翩p翮hl翳y糸ms絷z綦q綮q繇yz纛d麸f麴q赳j趄jq趔l趑cz趱z赧n赭z豇j豉cs酊d酐gh酎z酏y酤g酢cz酡dt酰x酩m酯z酽y酾s酲c酴t酹l醌k醅p醐" +
        "h醍t醑x醢h醣t醪l醭b醮jqz醯x醵j醴l醺x豕s鹾c趸d跫q踅cx蹙c蹩b趵bcpz趿qst趼jy趺f跄q跖z跗f跚s跞l跎t跏j跛bp跆t跬kx跷q跸b跣sx跹x跻j跤jq踉l跽j踔cdtz踝h踟c踬z踮d踣bp踯z踺j蹀d踹cds" +
        "踵z踽j踱cd蹉c蹁p蹂r蹑n蹒p蹊qx蹰c蹶gj蹼p蹯f蹴cjz躅z躏l躔cz躐l躜z躞x豸z貂d貊m貅x貘m貔p斛h觖gjk觞s觚g觜z觥g觫s觯z訾z謦q靓jl雩xy雳l雯w霆t霁j霈p霏f霎s霪y霭a霰sx霾lm龀c龃j龅b龆t龇z" +
        "龈ky龉y龊c龌w黾m鼋y鼍t隹cwz隼s隽j雎j雒l瞿jq雠c銎q銮l鋈w錾z鍪m鏊a鎏l鐾b鑫x鱿y鲂f鲅b鲆p鲇n鲈l稣s鲋f鲎h鲐t鲑gx鲒j鲔w鲕e鲚j鲛j鲞x鲟x鲠g鲡l鲢l鲣j鲥s鲦t鲧g鲨s鲩h鲫j鲭qz鲮l鲰z鲱f鲲k鲳c" +
        "鲴g鲵n鲶n鲷d鲺s鲻z鲼f鲽d鳄e鳅q鳆f鳇h鳊b鳋s鳌a鳍q鳎t鳏g鳐y鳓l鳔b鳕x鳗m鳘m鳙y鳜g鳝s鳟z鳢l靼d鞅y鞑d鞒q鞔m鞯j鞫jq鞣r鞲g鞴bf骱jx骰gt骷k鹘gh骶d骺h骼g髁k髀b髅l髂gq髋k髌b髑d魅m魃b魇y魉l" +
        "魈x魍w魑c飨x餍y餮t饕t饔y髟bps髡k髦m髯r髫t髻j髭z髹x鬈q鬏j鬓b鬟h鬣l麽m麾h縻m麂j麇jq麈z麋m麒q鏖ab麝s麟l黛d黜c黝y黠x黟y黢q黩d黧l黥q黪c黯a鼢f鼬y鼯w鼹y鼷x鼽q鼾h齄z個g們m這yz為w說s時s對" +
        "d開kq關gw與y來l裡l麼m誰s經j過gh發bf現x實sz價jq錢jq車cj馬m鳥dnq魚y長cz門m問w間j東d學hjx習x書s寫x愛a";

    private static readonly System.Collections.Generic.Dictionary<char, string> Map = Build();

    /// <summary>Initials for one character; false when the table has no reading for it.</summary>
    public static bool TryGetInitials(char c, out string initials)
    {
        if (Map.TryGetValue(c, out var found))
        {
            initials = found;
            return true;
        }
        initials = string.Empty;
        return false;
    }

    private static System.Collections.Generic.Dictionary<char, string> Build()
    {
        var map = new System.Collections.Generic.Dictionary<char, string>(EntryCount);
        int i = 0;
        while (i < Data.Length)
        {
            char han = Data[i++];
            int start = i;
            while (i < Data.Length && Data[i] >= (char)0x61 && Data[i] <= (char)0x7A)
            {
                i++;
            }
            if (i > start)
            {
                map[han] = Data.Substring(start, i - start);
            }
        }
        return map;
    }
}